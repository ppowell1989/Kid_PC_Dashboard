using System.Net.Http.Json;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>Last good rules from the hub, plus a fallback for when the hub is unreachable.</summary>
public sealed class StateCache
{
    private readonly object _gate = new();
    private Rules? _rules;
    private DateTimeOffset _fetchedAt;
    private bool _reachable;
    private bool _locked = true;
    private readonly List<ParentMessage> _messages = [];
    private string _voice = "";
    private DateTimeOffset? _graceUntil;
    private bool _inGame, _finishing;
    private List<int> _graceGames = [];

    /// <summary>When he last had a game or a call open, for updates that wait for a quiet moment.</summary>
    public QuietTime Quiet { get; } = new();

    /// <summary>One of his approved games is running: only then is "Finish my game" for him.</summary>
    public bool InGame { get { lock (_gate) return _inGame; } set { lock (_gate) _inGame = value; } }

    /// <summary>He pressed "Finish my game": the game he is in stays open past his time (Overtime.cs).</summary>
    public bool Finishing { get { lock (_gate) return _finishing; } set { lock (_gate) _finishing = value; } }

    /// <summary>The games that may go on until GraceUntil.</summary>
    public List<int> GraceGames { set { lock (_gate) _graceGames = value; } }

    /// <summary>Set while a game is in its last minutes after time ran out (null otherwise). The shell shows it.</summary>
    public DateTimeOffset? GraceUntil { get { lock (_gate) return _graceUntil; } set { lock (_gate) _graceUntil = value; } }

    /// <summary>Which voice room the shell has open ("", "family" or "friends"), reported to the hub for the Family row.</summary>
    public string Voice { get { lock (_gate) return _voice; } set { lock (_gate) _voice = value; } }

    public void RemoveMessage(int id) { lock (_gate) _messages.RemoveAll(m => m.Id == id); }
    public void AddMessage(ParentMessage m) { lock (_gate) { _messages.Add(m); if (_messages.Count > 5) _messages.RemoveAt(0); } }

    // The lock comes with the rules. Setting it later left a gap after every start-up and sign-in in which the
    // shell had today's rules but still the "locked" this cache starts with, and showed "time's up" with time left.
    public void Set(Rules rules)
    {
        lock (_gate) { _rules = rules; _fetchedAt = DateTimeOffset.Now; _reachable = true; _locked = rules.Time.Locked; }
        Save(rules);
    }

    // The last rules, on disk, so a PC restarted while the home server is down still knows today's time left instead of
    // staying locked until the server is back. Only used on the day they were fetched; the offline countdown below
    // keeps running from when they were fetched, so a restart never gives time back.
    private static readonly string SavedFile = Path.Combine(DeviceConfig.Dir, "last-rules.json");
    private DateTimeOffset _savedAt;

    private void Save(Rules rules)
    {
        if (DateTimeOffset.Now - _savedAt < TimeSpan.FromMinutes(1)) return;   // not every poll
        _savedAt = DateTimeOffset.Now;
        try
        {
            var tmp = SavedFile + ".tmp";
            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(rules, Json.Options));
            File.Move(tmp, SavedFile, overwrite: true);
        }
        catch { /* only a fallback */ }
    }

    /// <summary>At helper start: today's saved rules, if any, until the hub answers. Not reachable, not unlocked:
    /// the usual offline rules (count down from when they were fetched) decide.</summary>
    public void LoadSaved()
    {
        try
        {
            if (!File.Exists(SavedFile)) return;
            var at = new DateTimeOffset(File.GetLastWriteTime(SavedFile));
            if (at.Date != DateTimeOffset.Now.Date) return;     // yesterday's time doesn't carry over
            var rules = System.Text.Json.JsonSerializer.Deserialize<Rules>(File.ReadAllText(SavedFile), Json.Options);
            if (rules is null) return;
            lock (_gate) { if (_rules is null) { _rules = rules; _fetchedAt = at; _reachable = false; } }
        }
        catch { /* start the old way: locked until the hub answers */ }
    }
    public void MarkUnreachable() { lock (_gate) _reachable = false; }
    public void SetLocked(bool locked) { lock (_gate) _locked = locked; }

    public Rules? Rules { get { lock (_gate) return _rules; } }

    public ShellState Snapshot(IEnumerable<int> installed, List<Nudge>? nudges = null, Dictionary<int, string>? installing = null,
        Dictionary<int, int>? percent = null, List<string>? signIn = null)
    {
        lock (_gate)
        {
            _messages.RemoveAll(m => DateTimeOffset.Now - m.At > TimeSpan.FromMinutes(30));
            return new ShellState(_rules, installed.ToList(), _locked, _reachable, _fetchedAt, [.. _messages], nudges, installing, percent, signIn, _graceUntil, _inGame, _finishing, _graceGames);
        }
    }

    /// <summary>
    /// Offline policy. GUESS: if the hub has been unreachable for over 15 minutes, keep counting down
    /// from the last known minutes_left locally and lock at zero, rather than failing open.
    /// </summary>
    public bool OfflineLocked(int minutesSinceFetch)
    {
        lock (_gate)
        {
            if (_rules is null) return true;               // never heard from the hub: stay locked
            return _rules.Time.MinutesLeft - minutesSinceFetch <= 0;
        }
    }

    public DateTimeOffset FetchedAt { get { lock (_gate) return _fetchedAt; } }
}

/// <summary>Every PollSeconds: report what is running, pull rules, enforce them.</summary>
public sealed class HubSync(HttpClient http, DeviceConfig cfg, StateCache cache, GameLibrary library, Enforcer enforcer, ChromePolicy chrome, AppInstaller apps, EventQueue events, CommandRunner commands, Updater updater, NetworkFilter dns, GameDeployer deployer, KidLockdown lockdown, AppControl appControl, SteamLock steamLock, SteamGifts steamGifts, SteamLicences steamLicences, TimeZoneSync clock, GamePrograms gamePrograms, AskForAdmin askForAdmin, GameFirewall gameFirewall, SteamRuntimes steamRuntimes, AddOns addons, ILogger<HubSync> log)
    : BackgroundService
{
    // Play the hub never heard about, because it couldn't be reached (network cable out, Wi-Fi off, hub down).
    // Kept on disk so a restart doesn't forget it, and handed to the hub with the next heartbeat that gets
    // through. Without this, unplugging the network was free play time: the PC locked itself once the
    // minutes it knew about ran out, but the hub had counted none of them and unlocked it again.
    private static readonly string OfflineFile = Path.Combine(DeviceConfig.Dir, "offline-seconds.txt");
    private double _offlineSeconds = ReadOffline();
    private readonly Overtime _overtime = new();

    private static double ReadOffline()
    {
        try { return Math.Clamp(double.Parse(File.ReadAllText(OfflineFile), System.Globalization.CultureInfo.InvariantCulture), 0, 24 * 3600); }
        catch { return 0; }
    }

    private void SaveOffline()
    {
        try { File.WriteAllText(OfflineFile, _offlineSeconds.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)); }
        catch (Exception ex) { log.LogWarning("could not save offline play time: {Msg}", ex.Message); }
    }

    private (string Key, DateTimeOffset At) _epicSent = ("", DateTimeOffset.MinValue);
    private DateTimeOffset _hbRefusedLogged = DateTimeOffset.MinValue;   // a refused heartbeat is logged once per 10 minutes

    /// <summary>The games on the Epic account signed in on this PC, so the hub's game search can offer them. Sent only
    /// when the list changed or every half hour (it can be a few hundred games), otherwise null.</summary>
    private (object? List, string Key) EpicLibraryToSend()
    {
        if (!Epic.LauncherInstalled) return (null, "");
        var lib = library.EpicLibrary();
        var key = string.Join("|", lib.Select(e => e.AppName));
        if (key == _epicSent.Key && DateTimeOffset.Now - _epicSent.At < TimeSpan.FromMinutes(30)) return (null, key);
        return (lib.Select(e => new { app = e.AppName, title = e.Title, image_url = e.ImageUrl }).ToList(), key);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var lastLoop = DateTimeOffset.UtcNow;
        var paused = false;   // a parent's pause, as of the last look
        cache.LoadSaved();   // today's time left survives a restart while the home server is down
        while (!ct.IsCancellationRequested)
        {
            // Time since the last look, capped so a PC that slept doesn't count the nap as play.
            var elapsed = Math.Clamp((DateTimeOffset.UtcNow - lastLoop).TotalSeconds, 0, 60);
            lastLoop = DateTimeOffset.UtcNow;
            var kidHere = Sessions.KidIsAtConsole(cfg.KidUser);
            var activity = kidHere ? library.CurrentActivity(cache.Rules, Sessions.ConsoleSessionId, appControl.Allowed) : new Activity("", false, []);
            var storeGame = activity.Processes.Any(p => p.Kind is "steam" or "battlenet" or "epic" or "minecraft" or "direct");
            cache.InGame = activity.Processes.Any(p => p.Approved is not null);
            if (Updater.IsGame(activity)) cache.Quiet.Busy();
            PcHealth.CurrentGame = activity.Title;
            PcHealth.GameRunning = storeGame;
            try
            {
                await events.FlushAsync(http, ct);
                var appStates = apps.Status.ToDictionary(kv => kv.Key, kv => new { state = kv.Value.State, detail = kv.Value.Detail });
                appStates["kidspc"] = new { state = updater.Status.State, detail = updater.Status.Detail };
                appStates["webfilter"] = new { state = dns.Status.State, detail = dns.Status.Detail };
                var owed = (int)(_offlineSeconds / 60);
                var games = deployer.Status.ToDictionary(kv => kv.Key.ToString(), kv => new { state = kv.Value.State, detail = kv.Value.Detail, done_bytes = kv.Value.DoneBytes, total_bytes = kv.Value.TotalBytes, retry = kv.Value.Retry, stage = kv.Value.Stage, store_log = kv.Value.StoreLog });
                var (epicLib, epicKey) = EpicLibraryToSend();
                var sent = DateTimeOffset.UtcNow;
                var hb = await http.PostAsJsonAsync("/api/device/heartbeat", new { running = activity.Title, active = activity.Active, apps = appStates, game_id = activity.GameId, voice = kidHere ? cache.Voice : "", offline_minutes = owed, finishing = cache.GraceUntil is not null, games, disk_free_gb = deployer.FreeGb(), computer = Environment.MachineName,
                    steam_account = deployer.SteamAccountHere() is { } sa ? new { id = sa.Id, name = sa.Name, login = sa.Login } : null,
                    epic_library = epicLib, signins = deployer.SignedIn() }, ct);
                clock.CheckClock(hb.Headers.Date, DateTimeOffset.UtcNow - sent);
                if (!hb.IsSuccessStatusCode && DateTimeOffset.Now - _hbRefusedLogged > TimeSpan.FromMinutes(10))
                {
                    // The hub answered but refused the check-in: it shows this PC as off until one gets through. Say why.
                    _hbRefusedLogged = DateTimeOffset.Now;
                    var why = await hb.Content.ReadAsStringAsync(ct);
                    log.LogWarning("hub refused the heartbeat: {Code} {Why}", (int)hb.StatusCode, why.Length > 500 ? why[..500] : why);
                }
                if (epicLib is not null && hb.IsSuccessStatusCode) _epicSent = (epicKey, DateTimeOffset.Now);
                if (owed > 0 && hb.IsSuccessStatusCode)
                {
                    log.LogInformation("told the hub about {Minutes} minutes played while it was unreachable", owed);
                    _offlineSeconds -= owed * 60;
                    SaveOffline();
                }
                var rules = await http.GetFromJsonAsync<Rules>("/api/device/rules", Json.Options, ct);
                if (rules is not null)
                {
                    cache.Set(rules);
                    chrome.Apply(rules.Web);
                    dns.Apply(rules.Web.Dns);
                    clock.Apply(rules.Timezone);
                    apps.Ensure(rules.ManagedApps ?? ["steam", "chrome"]);
                    // Approved games go on by themselves. A game the kid is playing is never interrupted for it.
                    try { deployer.Tick(rules, kidHere, storeGame); }
                    catch (Exception ex) { log.LogWarning("game installs: {Msg}", ex.Message); }
                    await commands.RunAsync(rules.Commands ?? [], ct);
                    await steamLicences.ReportAsync(http, deployer.SteamAccountHere()?.Id, ct);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                cache.MarkUnreachable();
                log.LogWarning("hub unreachable: {Message}", ex.Message);
                if (activity.Active && cache.GraceUntil is null && !paused)   // finishing a match isn't counted as play, nor is a game waiting under a pause
                {
                    _offlineSeconds = Math.Min(_offlineSeconds + elapsed, 24 * 3600);
                    SaveOffline();
                }
            }

            var rulesNow = cache.Rules;
            // What may run in his account and the Steam store, from the newest rules (or the saved ones while the hub is away).
            if (rulesNow is not null)
            {
                appControl.Apply(rulesNow);
                steamLock.Apply(rulesNow.Lockdown);
                steamGifts.Tick(rulesNow.Lockdown, kidHere, storeGame);
            }
            var minutesStale = (int)(DateTimeOffset.Now - cache.FetchedAt).TotalMinutes;
            var locked = rulesNow is null
                ? true
                : minutesStale > 15 ? cache.OfflineLocked(minutesStale) : rulesNow.Time.Locked;

            // Paused by a parent: his games stay open under the lock screen. Not when the lock comes from the offline countdown.
            paused = locked && minutesStale <= 15 && rulesNow?.Time.LockReason == "paused";

            // Time ran out in the middle of a game: it goes on for a few minutes, or until he leaves it when he pressed
            // "Finish my game". Bedtime too: leaving a match early can get his account punished at any hour.
            var (since, names) = (_overtime.Since, _overtime.Games);
            var playing = activity.Processes.Where(p => p.Approved is not null).Select(p => p.Approved!.Id).Distinct().ToArray();
            var asked = cache.Finishing;
            var until = _overtime.Tick(locked, paused ? "paused" : "time", playing, asked, rulesNow?.GraceMinutes ?? 0, rulesNow?.FinishMinutes ?? 0, DateTimeOffset.Now);
            cache.GraceUntil = until;
            cache.GraceGames = [.. _overtime.Games];
            if (since is { } began && until is null && !paused && asked && (int)Math.Round((DateTimeOffset.Now - began).TotalMinutes) is > 0 and var over)
                events.Add("finish_game", $"{string.Join(" and ", rulesNow?.Games.Where(g => names.Contains(g.Id)).Select(g => g.Title) ?? [])}, {over} min after time ran out");
            if (asked && until is null && !paused && (locked || rulesNow?.Time.Warn != true)) cache.Finishing = false;   // over, or he got more time
            locked = locked && until is null;

            cache.SetLocked(locked);
            if (kidHere) enforcer.Enforce(locked, activity, until is null ? null : _overtime.Games, paused ? _overtime.Paused : null);
            lockdown.Tick(kidHere, Sessions.ConsoleSessionId);
            // Approved games open without a parent's password: which programs they are, their rights, and the firewall.
            gamePrograms.Tick(rulesNow, storeGame);
            askForAdmin.Tick();
            gameFirewall.Tick();
            steamRuntimes.Tick();
            appControl.ReportRefused(kidHere);
            try { addons.Tick(kidHere); }
            catch (Exception ex) { log.LogWarning("CurseForge: {Msg}", ex.Message); }
            WindowsUpdateGuard.Tick(events, log);
            await Task.Delay(TimeSpan.FromSeconds(cfg.PollSeconds), ct);
        }
    }
}
