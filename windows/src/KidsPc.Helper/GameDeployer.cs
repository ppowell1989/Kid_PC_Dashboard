using System.Diagnostics;
using System.Security.Principal;
using System.Text.RegularExpressions;
using KidsPc.Shared;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>A Steam account, as Steam's loginusers.vdf on the PC names it.</summary>
public sealed record SteamAccount(string Id, string Name, string Login);

/// <summary>Where one approved game stands on this PC, as reported to the hub. Retry is the hub's "Try again" round it belongs to.
/// Stage is a few words on exactly what the store is doing right now ("Waiting for Steam", "Downloading", "Installing",
/// "Checking files", "Paused"): it goes on the kid's tile and the parents' PCs page, so "on its way" is never all anyone sees.</summary>
public sealed record GameInstallStatus(string State, string Detail = "", long DoneBytes = 0, long TotalBytes = 0, int Retry = 0, string Stage = "", string StoreLog = "");

/// <summary>
/// Puts the games on the hub's install list onto this PC by themselves, like software pushed out by an IT office:
/// a parent approves a game, and nobody has to touch the PC. Runs every poll from <see cref="HubSync"/> and reports
/// each game's state, with progress, in the next heartbeat.
///
/// Steam: the helper writes the game's appmanifest into Steam's library marked "needs downloading", and gets Steam
/// (which runs as the kid, signed in to his account) to read it, by starting or restarting Steam in his session through
/// the shell. Steam then downloads it like any update, and its manifest says how far it got.
/// Battle.net: has no supported way to be told from outside. The shell runs Battle.net's --exec="install CODE" (GUESS)
/// and the helper watches the game's folder grow.
/// Epic: the shell opens the Epic launcher's own Install box for the game (its com.epicgames.launcher:// link), where
/// someone at the PC presses Install once; the helper follows the launcher's install record and the game's folder.
/// Minecraft: the shell opens the Minecraft Launcher on the kid's screen, where pressing Play (Java) or Install
/// (Bedrock) once downloads the game; the helper watches for the game's files.
/// Installer share ("direct" games): the helper runs the installer itself, silently, as SYSTEM.
/// What a store needs from a person (signing in once, owning the game) is found and reported in plain words.
/// </summary>
public sealed partial class GameDeployer(DeviceConfig cfg, GameLibrary library, AppInstaller apps, EventQueue events, ILogger<GameDeployer> log)
{
    private sealed class Attempt
    {
        public int Retry;
        public DateTimeOffset Started = DateTimeOffset.Now;
        public bool ManifestWritten;
        public bool NeedsKick;
        public DateTimeOffset? KickedAt;
        public bool Restarted;                // the kick restarted Steam (rather than starting it)
        public DateTimeOffset? PromptedAt;    // Steam's Install box was opened for a free game not on his account yet
        public long LogOffset = -1;           // Steam's content_log.txt length when this attempt began: only newer lines are about it
        public long LastSize = -1;            // Battle.net: folder size last time, and since when it hasn't changed
        public DateTimeOffset SizeSince = DateTimeOffset.Now;
        public DateTimeOffset SizedAt = DateTimeOffset.MinValue;
        public Task? Running;                 // installer-share install in flight
    }

    private readonly object _gate = new();
    private readonly Dictionary<int, GameInstallStatus> _status = [];
    private readonly Dictionary<int, Attempt> _attempts = [];
    private readonly List<(Nudge Nudge, DateTimeOffset At)> _nudges = [];
    private DateTimeOffset _lastSteamKick = DateTimeOffset.MinValue;
    private DateTimeOffset? _steamSeenSince;     // when Steam was first seen running in the kid's session this time
    private string _kidName = "him";
    private Dictionary<int, string> _launcherOf = [];

    // Steam's StateFlags bits (from the Steam client's EAppState).
    private const long UpdateRequired = 2, FullyInstalled = 4, UpdateRunning = 256, UpdatePaused = 512, UpdateStarted = 1024,
        Validating = 131072, Preallocating = 524288, Downloading = 1048576, Staging = 2097152, Committing = 4194304;
    private const long Busy = UpdateRunning | Validating | Preallocating | Downloading | Staging | Committing;

    private static readonly TimeSpan KickGap = TimeSpan.FromMinutes(3);       // at most one Steam restart this often
    private static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(10);   // a store that was nudged and did nothing for this long
    private static readonly TimeSpan PromptAfter = TimeSpan.FromMinutes(4);   // Steam was kicked and hasn't started: open its Install box

    public IReadOnlyDictionary<int, GameInstallStatus> Status { get { lock (_gate) return new Dictionary<int, GameInstallStatus>(_status); } }

    public void AddNudge(string kind)
    {
        lock (_gate) _nudges.Add((new Nudge($"{kind}-{DateTimeOffset.Now.ToUnixTimeSeconds()}", kind), DateTimeOffset.Now));
    }

    /// <summary>Things for the shell to do in the kid's session. Each stays on offer for two minutes; the shell does each Id once.</summary>
    public List<Nudge> Nudges()
    {
        lock (_gate)
        {
            _nudges.RemoveAll(n => DateTimeOffset.Now - n.At > TimeSpan.FromMinutes(2));
            return _nudges.Select(n => n.Nudge).ToList();
        }
    }

    /// <summary>Games on their way, with the few words their tile shows instead of "Install" or "Play": what is really
    /// happening ("Waiting for Steam", "Downloading 45%"), or that a grown-up has to do something first.</summary>
    public Dictionary<int, string> Captions()
    {
        lock (_gate)
            return _status.Where(kv => kv.Value.State is "installing" or "waiting" or "queued" or "needs_signin" or "not_owned" or "no_space" or "stuck" or "failed")
                .ToDictionary(kv => kv.Key, kv => KidWords(kv.Value));
    }

    private static string KidWords(GameInstallStatus s) => s.State switch
    {
        "installing" when Pct(s) is { } p && s.Stage is "" or "Downloading" => $"Downloading {p}%",
        "installing" => s.Stage is "" ? "Installing" : s.Stage,
        "waiting" or "queued" => s.Stage is "" ? "Starting soon" : s.Stage,
        _ => "Waiting for Mom or Dad",
    };

    private static int? Pct(GameInstallStatus s) => s.TotalBytes > 0 ? (int)Math.Min(99, s.DoneBytes * 100 / s.TotalBytes) : null;

    /// <summary>Games a parent asked to take off this PC that haven't gone yet.</summary>
    public HashSet<int> Removing()
    {
        lock (_gate) return _status.Where(kv => kv.Value.State == "removing").Select(kv => kv.Key).ToHashSet();
    }

    /// <summary>How far each download is, for the bar on its tile.</summary>
    public Dictionary<int, int> Percents()
    {
        lock (_gate)
            return _status.Where(kv => kv.Value.State == "installing" && Pct(kv.Value) is not null)
                .ToDictionary(kv => kv.Key, kv => Pct(kv.Value)!.Value);
    }

    /// <summary>Stores waiting for someone to sign in on this PC. The shell leaves their windows on screen for that.</summary>
    public List<string> SignInNeeded()
    {
        lock (_gate)
            return _status.Where(kv => (kv.Value.State == "needs_signin" || kv.Value.Stage is EpicPress or MinecraftPlay or MinecraftInstall) && _launcherOf.ContainsKey(kv.Key))
                .Select(kv => _launcherOf[kv.Key])
                .Concat(_signInAsked.Where(kv => DateTimeOffset.Now < kv.Value).Select(kv => kv.Key))
                .Distinct().ToList();
    }

    private readonly Dictionary<string, DateTimeOffset> _signInAsked = [];   // store -> until when a parent's "Sign in" keeps it on screen

    /// <summary>A parent pressed Sign in for a store on the PCs page: open that store on the kid's screen (in his session,
    /// where it runs as him) and keep its windows up for 15 minutes so its sign-in can be done. Returns what to tell the
    /// parent.</summary>
    public (bool Ok, string Result) OpenSignIn(string store, bool kidHere)
    {
        var name = store switch { "steam" => "Steam", "battlenet" => "Battle.net", "epic" => "Epic Games", "minecraft" => "the Minecraft Launcher", "xbox" => "the Xbox app", "msstore" => "the Microsoft Store", _ => "" };
        if (name == "") return (false, "unknown store");
        var installed = store switch
        {
            "steam" => File.Exists(Path.Combine(cfg.SteamPath, "steam.exe")),
            "battlenet" => File.Exists(cfg.BattleNetPath),
            "minecraft" => Minecraft.LauncherInstalled,
            // Not on the PC yet: its Store page opens instead, where one press of Install puts it on.
            "xbox" or "msstore" => true,
            _ => Epic.LauncherInstalled,
        };
        if (!installed) return (false, $"{name} isn't on this PC yet");
        if (!kidHere) return (false, $"{_kidName} isn't signed in on the PC, so there's no screen to open {name} on");
        lock (_gate)
        {
            _signInAsked[store] = DateTimeOffset.Now.AddMinutes(15);
            _nudges.Add((new Nudge($"signin-{store}-{DateTimeOffset.Now.ToUnixTimeSeconds()}", store switch { "epic" => "epic_start", "minecraft" => "minecraft_start", "xbox" => "xbox_start", "msstore" => "msstore_start", _ => $"{store}_signin" }), DateTimeOffset.Now));
        }
        log.LogInformation("opening {Store} on the kid's screen for a sign-in", name);
        return (true, $"{name} is opening on the screen");
    }

    /// <summary>Whether each store app on the PC is signed in, for the PCs page (null = can't tell or not on the PC).</summary>
    public Dictionary<string, bool?> SignedIn() => SignedInFor(Epic.Profile = KidProfile());

    private Dictionary<string, bool?> SignedInFor(string _) => new()
    {
        ["steam"] = File.Exists(Path.Combine(cfg.SteamPath, "steam.exe")) ? SteamSignedInNow() ?? (SteamEverSignedIn() ? null : false) : null,
        ["battlenet"] = File.Exists(cfg.BattleNetPath) ? BattleNetSignedIn() : null,
        ["epic"] = Epic.LauncherInstalled ? EpicSignedIn() : null,
        ["minecraft"] = Minecraft.LauncherInstalled ? MinecraftSignedIn() : null,
    };

    /// <summary>Free space on the drive games go to, in GB, for the parents' PC page.</summary>
    public double? FreeGb()
    {
        try { return Math.Round(new DriveInfo(Path.GetPathRoot(cfg.SteamPath)!).AvailableFreeSpace / (double)(1L << 30), 1); }
        catch { return null; }
    }

    public void Tick(Rules rules, bool kidHere, bool gameRunning)
    {
        _kidName = rules.Kid.Name;
        Epic.Profile = KidProfile();   // the new Epic launcher lives in the kid's own folder
        _launcherOf = rules.Games.ToDictionary(g => g.Id, g => g.Launcher);
        ReportBattleNetProducts();
        var items = (rules.Installs ?? []).GroupBy(i => i.GameId).ToDictionary(g => g.Key, g => g.First());
        var wanted = items.ToDictionary(kv => kv.Key, kv => kv.Value.Retry);
        var removing = (rules.Uninstalls ?? []).GroupBy(i => i.GameId).ToDictionary(g => g.Key, g => g.First().Retry);
        var installed = library.InstalledGameIds(rules).ToHashSet();
        var steamHere = kidHere && SteamRunning();
        _steamSeenSince = steamHere ? _steamSeenSince ?? DateTimeOffset.Now : null;

        lock (_gate)
        {
            foreach (var id in _status.Keys.Where(id => rules.Games.All(g => g.Id != id)).ToList()) { _status.Remove(id); _attempts.Remove(id); }

            foreach (var g in rules.Games)
            {
                var toRemove = removing.TryGetValue(g.Id, out var retry);
                var isWanted = !toRemove && wanted.TryGetValue(g.Id, out retry);
                if (!_attempts.TryGetValue(g.Id, out var at) || at.Retry != retry)
                    _attempts[g.Id] = at = new Attempt { Retry = retry };

                GameInstallStatus st;
                if (toRemove) st = Remove(g, at, kidHere, gameRunning);
                else if (g.Launcher == "battlenet") st = BattleNet(g, at, isWanted, kidHere);   // its folder appears long before it is done
                else if (g.Launcher == "epic") st = EpicGame(g, at, isWanted, kidHere, gameRunning);
                else if (g.Launcher == "minecraft") st = MinecraftGame(g, at, isWanted, installed.Contains(g.Id), kidHere, gameRunning);
                else if (installed.Contains(g.Id)) st = new("installed");
                else if (!isWanted) st = new("not_installed");
                else st = g.Launcher switch
                {
                    "steam" => Steam(g, at, items[g.Id], kidHere, steamHere, gameRunning),
                    "direct" => Direct(g, at),
                    "gamepass" => new("manual", "Game Pass games install from the Xbox app on the PC for now."),
                    _ => new("manual", "The hub doesn't know how to install this kind of game."),
                };
                st = st with { Retry = retry };
                if (_status.TryGetValue(g.Id, out var before) && before.State != st.State)
                    log.LogInformation("game {Title}: {From} -> {To} {Detail}", g.Title, before.State, st.State, st.Detail);
                _status[g.Id] = st;
            }

            // One Steam start or restart picks up every game written since. Never while a game is running, never
            // in the middle of another download (Steam would pause it), and not more than once every few minutes.
            var kick = _attempts.Values.Where(a => a.NeedsKick).ToList();
            var steamBusy = rules.Games.Any(g => g.Launcher == "steam" && _status.GetValueOrDefault(g.Id)?.State == "installing");
            if (kick.Count > 0 && kidHere && !gameRunning && !steamBusy && DateTimeOffset.Now - _lastSteamKick > KickGap)
            {
                _lastSteamKick = DateTimeOffset.Now;
                var kind = steamHere ? "steam_restart" : "steam_start";
                _nudges.Add((new Nudge($"{kind}-{DateTimeOffset.Now.ToUnixTimeSeconds()}", kind), DateTimeOffset.Now));
                foreach (var a in kick) { a.NeedsKick = false; a.KickedAt = DateTimeOffset.Now; a.Restarted = steamHere; }
                log.LogInformation("asked the shell to {Kind} so Steam picks up {Count} new game(s)", kind, kick.Count);
            }
        }
    }

    // ------------------------------------------------------------------ Steam

    private GameInstallStatus Steam(Game g, Attempt at, InstallItem item, bool kidHere, bool steamHere, bool gameRunning)
    {
        if (LauncherNotReady("steam", "Steam") is { } wait) return wait;
        var m = library.SteamManifest(g.LaunchRef);
        // A free game that isn't on his Steam account yet: Steam ignores a written manifest for it (no licence), and
        // only its own Install box adds the free licence. So open that box on his screen once; one press does the rest.
        if (item.Owned == false && item.Free && (m is null || (m.BytesDownloaded == 0 && m.BytesStaged == 0 && (m.Flags & Busy) == 0)))
        {
            if (!kidHere) return new("waiting", $"Starts when {_kidName} is signed in on the PC.", Stage: "Waiting for the PC");
            if (at.PromptedAt is null)
            {
                if (gameRunning) return new("waiting", $"Starts after {_kidName} closes his game, so it doesn't interrupt him.", Stage: "After his game");
                at.PromptedAt = DateTimeOffset.Now;
                _nudges.Add((new Nudge($"steam-prompt-{g.Id}-{at.Retry}-{DateTimeOffset.Now.ToUnixTimeSeconds()}", "steam_install_prompt", g.LaunchRef), DateTimeOffset.Now));
                events.Add("game_install_started", $"{g.Title} (Steam, free game added on the PC)");
            }
            return new("waiting", $"{g.Title} is free but isn't on his Steam account yet. Steam's Install box was opened on {_kidName}'s screen at " +
                $"{at.PromptedAt.Value:h:mm tt}: pressing Install there once adds it and starts the download.", Stage: "Press Install in Steam");
        }
        if (m is null)
        {
            // Steam deletes a manifest for a game the signed-in account can't download. GUESS: that is the usual reason.
            if (at.ManifestWritten && at.KickedAt is { } k && DateTimeOffset.Now - k > TimeSpan.FromMinutes(2) && steamHere)
                return new("not_owned", $"Steam turned it down. That usually means {_kidName}'s Steam account doesn't have it yet: buy it or add it (free games too), then press Try again.");
            if (!WriteManifest(g, at)) return new("failed", "Couldn't write to Steam's games folder on this PC.");
            m = library.SteamManifest(g.LaunchRef);
            if (m is null) return new("failed", "Couldn't write to Steam's games folder on this PC.");
        }
        if ((m.Flags & FullyInstalled) != 0 && (m.Flags & UpdateRequired) == 0) return new("installed");

        if (at.LogOffset >= 0 && SteamLogSays(g.LaunchRef, at.LogOffset) is { } said) return said;

        var total = Math.Max(m.BytesToDownload, m.BytesToStage);
        var done = m.BytesToDownload > 0 ? m.BytesDownloaded : m.BytesStaged;
        var free = FreeBytes(cfg.SteamPath);
        if (total > 0 && free is { } f && total - done > f + (512L << 20))
            return new("no_space", $"It needs {Gb(total - done)} more and the PC has {Gb(f)} free. Remove a game he no longer plays, then press Try again.");
        if ((m.Flags & Busy) != 0 || done > 0)
        {
            var (stage, says) = (m.Flags & UpdatePaused) != 0 ? ("Paused", "Paused in Steam. It carries on when Steam is told to, or after Try again.")
                : (m.Flags & Validating) != 0 ? ("Checking files", "Steam is checking the files it has so far.")
                : (m.Flags & Preallocating) != 0 ? ("Making room", "Steam is setting aside space on the drive for it.")
                : (m.Flags & (Staging | Committing)) != 0 ? ("Installing", "Downloaded. Steam is unpacking it.")
                : ("Downloading", "");
            return new("installing", says, done, total, Stage: stage);
        }

        if (!kidHere) return new("waiting", $"Starts when {_kidName} is signed in on the PC. Steam downloads it then, even on the lock screen.", Stage: "Waiting for the PC");
        if (!SteamEverSignedIn())
            return new("needs_signin", $"Steam has never been signed in on {_kidName}'s PC. Sign in once with {_kidName}'s Steam account and tick Remember me. After that, games install by themselves.", Stage: "Needs Steam sign-in");
        if (steamHere && SteamSignedInNow() == false && _steamSeenSince is { } since && DateTimeOffset.Now - since > TimeSpan.FromMinutes(1))
            return new("needs_signin", $"Steam is open on {_kidName}'s PC but signed out. Sign in once with his Steam account and tick Remember me.", Stage: "Needs Steam sign-in");

        if (at.KickedAt is null)
        {
            at.NeedsKick = true;
            return gameRunning
                ? new("waiting", $"Starts after {_kidName} closes his game, so it doesn't interrupt him.", Stage: "After his game")
                : new("waiting", "Handing it to Steam. Steam starts or restarts in the background within a few minutes.", Stage: "Starting Steam");
        }
        var kicked = $"Steam was {(at.Restarted ? "restarted" : "started")} at {at.KickedAt.Value:h:mm tt} to pick it up";
        var steamSaid = at.LogOffset >= 0 ? SteamLogTail(g.LaunchRef, at.LogOffset) : "";
        // Steam took the manifest but isn't downloading. On the real test PC this is what a game the account doesn't
        // own does (Brawlhalla, Moving Out, 2026-11-25), and the hub can only know ownership with a Steam Web API key.
        // So don't sit there for ten minutes: open Steam's own Install box for it on his screen once. For a game he
        // owns, or a free one, one press there starts it; for one he doesn't, Steam says so on the spot.
        if (at.PromptedAt is null && DateTimeOffset.Now - at.KickedAt > PromptAfter && steamHere && !gameRunning)
        {
            at.PromptedAt = DateTimeOffset.Now;
            _nudges.Add((new Nudge($"steam-prompt-{g.Id}-{at.Retry}-{DateTimeOffset.Now.ToUnixTimeSeconds()}", "steam_install_prompt", g.LaunchRef), DateTimeOffset.Now));
            log.LogInformation("Steam didn't start {Title} by itself; opened its Install box on the kid's screen", g.Title);
        }
        if (at.PromptedAt is { } asked)
        {
            var box = $"Steam didn't start it by itself, so Steam's Install box for it was opened on {_kidName}'s screen at {asked:h:mm tt}. " +
                "Pressing Install there once starts the download. If Steam says the game isn't on his account, buy it or add it (free games too), then press Try again.";
            return DateTimeOffset.Now - asked > StuckAfter
                ? new("stuck", box, Stage: "Stuck", StoreLog: steamSaid)
                : new("waiting", box, Stage: "Press Install in Steam", StoreLog: steamSaid);
        }
        if (DateTimeOffset.Now - at.KickedAt > StuckAfter)
            return new("stuck", $"{kicked}, but it hasn't downloaded anything since. Try again restarts Steam on the PC. If that doesn't work, open Steam on the PC and press Install on the game.", Stage: "Stuck", StoreLog: steamSaid);
        return new("waiting", $"{kicked}. It hasn't started downloading yet; that usually takes a minute or two.", Stage: "Waiting for Steam", StoreLog: steamSaid);
    }

    [GeneratedRegex("[^A-Za-z0-9 _.-]")]
    private static partial Regex NotForFolder();

    /// <summary>Tells Steam the game should be here and needs downloading. Steam reads manifests when it starts.</summary>
    private bool WriteManifest(Game g, Attempt at)
    {
        try
        {
            Directory.CreateDirectory(library.SteamApps);
            var dir = NotForFolder().Replace(g.Title, "").Trim();
            if (dir == "") dir = g.LaunchRef;
            var acf = $$"""
                "AppState"
                {
                	"appid"		"{{g.LaunchRef}}"
                	"Universe"		"1"
                	"name"		"{{g.Title.Replace("\"", "")}}"
                	"StateFlags"		"1026"
                	"installdir"		"{{dir}}"
                	"LastUpdated"		"0"
                	"SizeOnDisk"		"0"
                	"buildid"		"0"
                	"AutoUpdateBehavior"		"0"
                	"AllowOtherDownloadsWhileRunning"		"0"
                	"ScheduledAutoUpdate"		"0"
                }
                """;
            File.WriteAllText(Path.Combine(library.SteamApps, $"appmanifest_{g.LaunchRef}.acf"), acf.Replace("\n", "\r\n"));
            at.ManifestWritten = true;
            at.LogOffset = SteamLogLength();
            events.Add("game_install_started", $"{g.Title} (Steam)");
            log.LogInformation("wrote Steam manifest for {Title} ({AppId})", g.Title, g.LaunchRef);
            return true;
        }
        catch (Exception ex)
        {
            log.LogWarning("could not write Steam manifest for {AppId}: {Msg}", g.LaunchRef, ex.Message);
            return false;
        }
    }

    private string SteamLog => Path.Combine(cfg.SteamPath, "logs", "content_log.txt");

    private long SteamLogLength() { try { return new FileInfo(SteamLog).Length; } catch { return 0; } }

    [GeneratedRegex(@"\(([^)]+)\)\s*$")]
    private static partial Regex LastBrackets();

    /// <summary>Steam's own log lines about this game since the attempt began. GUESS at the wording, from what Steam
    /// prints when an update can't start, e.g. "AppID 440 update canceled : Failed to start update (No subscription)".</summary>
    private GameInstallStatus? SteamLogSays(string appId, long from)
    {
        try
        {
            using var fs = new FileStream(SteamLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < from) from = 0;          // Steam started a new log
            fs.Seek(from, SeekOrigin.Begin);
            using var r = new StreamReader(fs);
            GameInstallStatus? said = null;
            while (r.ReadLine() is { } line)
            {
                if (!line.Contains($"AppID {appId} ", StringComparison.OrdinalIgnoreCase)) continue;
                if (Regex.IsMatch(line, "no subscription|no license", RegexOptions.IgnoreCase))
                    said = new("not_owned", $"Steam says {_kidName}'s account doesn't have this game. Buy it or add it on his account (free games too), then press Try again.");
                else if (Regex.IsMatch(line, "disk space|not enough space", RegexOptions.IgnoreCase))
                    said = new("no_space", "Steam says there isn't enough room on the PC. Remove a game he no longer plays, then press Try again.");
                else if (Regex.IsMatch(line, "update canceled|failed to start update", RegexOptions.IgnoreCase))
                    said = new("failed", $"Steam stopped: {LastBrackets().Match(line).Groups[1].Value.Trim()}".TrimEnd(':', ' '));
                else if (Regex.IsMatch(line, "update (started|running)|state changed.*(downloading|update running)", RegexOptions.IgnoreCase))
                    said = null;                      // it got going after all
            }
            return said;
        }
        catch { return null; }
    }

    [GeneratedRegex(@"^\[[^\]]*\]\s*")]
    private static partial Regex LogStamp();

    /// <summary>The last few lines Steam wrote about this game since the attempt began, without their time stamps, so a
    /// parent (and whoever fixes this) can see Steam's own words when a game sits there without downloading. "" when
    /// Steam hasn't said anything about it.</summary>
    private string SteamLogTail(string appId, long from)
    {
        try
        {
            using var fs = new FileStream(SteamLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < from) from = 0;
            fs.Seek(from, SeekOrigin.Begin);
            using var r = new StreamReader(fs);
            var lines = new Queue<string>();
            while (r.ReadLine() is { } line)
            {
                if (!line.Contains($"AppID {appId} ", StringComparison.OrdinalIgnoreCase)) continue;
                lines.Enqueue(LogStamp().Replace(line, "").Trim());
                if (lines.Count > 3) lines.Dequeue();
            }
            var said = string.Join(" | ", lines);
            return said.Length > 300 ? said[^300..] : said;
        }
        catch { return ""; }
    }

    private static bool SteamRunning()
    {
        var session = Sessions.ConsoleSessionId;
        var procs = Process.GetProcessesByName("steam");
        try { return procs.Any(p => { try { return (uint)p.SessionId == session; } catch { return false; } }); }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    /// <summary>Somebody has signed in to Steam on this PC at least once (Steam remembers them in loginusers.vdf).</summary>
    private bool SteamEverSignedIn()
    {
        try
        {
            var f = Path.Combine(cfg.SteamPath, "config", "loginusers.vdf");
            return File.Exists(f) && File.ReadAllText(f).Contains("\"AccountName\"", StringComparison.OrdinalIgnoreCase);
        }
        catch { return true; }   // can't tell: don't send a parent to the PC for nothing
    }

    /// <summary>Steam in the kid's session is signed in right now (HKCU\Software\Valve\Steam\ActiveProcess\ActiveUser is
    /// his Steam id while signed in, 0 when not). Null when it can't be told.</summary>
    private bool? SteamSignedInNow()
    {
        try
        {
            if (KidSid() is not { } sid) return null;
            using var k = Registry.Users.OpenSubKey($@"{sid}\Software\Valve\Steam\ActiveProcess");
            return k?.GetValue("ActiveUser") is int id ? id != 0 : null;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ Battle.net

    private GameInstallStatus BattleNet(Game g, Attempt at, bool wanted, bool kidHere)
    {
        var folder = library.BattleNetFolder(g.LaunchRef);
        if (folder is null) return new("manual", "The hub doesn't know where Battle.net puts this game.");
        var exists = Directory.Exists(folder);
        if (exists && at.KickedAt is null) return new("installed");     // it was there before we did anything
        if (!wanted && !exists) return new("not_installed");

        if (exists)
        {
            // Battle.net says nothing from outside, so watch the folder: growing = installing, quiet for a while = done.
            if (DateTimeOffset.Now - at.SizedAt > TimeSpan.FromSeconds(60))
            {
                at.SizedAt = DateTimeOffset.Now;
                var size = FolderBytes(folder);
                if (size != at.LastSize) { at.LastSize = size; at.SizeSince = DateTimeOffset.Now; }
            }
            if (at.LastSize > 100L << 20 && DateTimeOffset.Now - at.SizeSince > TimeSpan.FromMinutes(5))
            {
                events.Add("game_installed", $"{g.Title} (Battle.net)");
                at.KickedAt = null;          // done: from now on the folder alone says installed
                return new("installed");
            }
            return new("installing", $"Battle.net is downloading it. {Gb(Math.Max(at.LastSize, 0))} on the PC so far.", Math.Max(at.LastSize, 0), 0, Stage: "Downloading");
        }

        if (LauncherNotReady("battlenet", "Battle.net") is { } wait) return wait;
        if (!kidHere) return new("waiting", $"Starts when {_kidName} is signed in on the PC.");
        // Battle.net says nothing about size before it starts, and a game that fills the drive breaks the whole PC.
        // So check against a rough size first (GUESS: current install sizes, rounded up).
        if (BattleNetSizesGb.TryGetValue(g.LaunchRef, out var needGb) && FreeBytes(cfg.BattleNetGamesRoot) is { } freeNow && freeNow < (long)(needGb * 1.1 * (1L << 30)))
            return new("no_space", $"{g.Title} needs about {needGb} GB and the PC has {Gb(freeNow)} free. Remove a game he no longer plays, then press Try again.", 0, (long)needGb << 30);
        if (!BattleNetSignedIn())
            return new("needs_signin", $"Battle.net has to be signed in on {_kidName}'s PC once, with a Blizzard account (yours or his). Tick Keep me logged in. After that, games install by themselves.");
        if (at.KickedAt is null)      // once per attempt; "Try again" on the dashboard starts a new attempt
        {
            at.KickedAt = DateTimeOffset.Now;
            _nudges.Add((new Nudge($"bnet-{g.Id}-{at.Retry}-{DateTimeOffset.Now.ToUnixTimeSeconds()}", "battlenet_install", g.LaunchRef), DateTimeOffset.Now));
            events.Add("game_install_started", $"{g.Title} (Battle.net)");
            return new("waiting", $"Asked Battle.net to install it at {DateTimeOffset.Now:h:mm tt}.", Stage: "Waiting for Battle.net");
        }
        if (DateTimeOffset.Now - at.KickedAt > StuckAfter)
            return new("stuck", "Battle.net didn't start the download. Press Try again. If that doesn't work, open Battle.net on the PC and press Install on the game.");
        return new("waiting", $"Battle.net was asked at {at.KickedAt.Value:h:mm tt} and hasn't started downloading yet.", Stage: "Waiting for Battle.net");
    }

    private static readonly Dictionary<string, int> BattleNetSizesGb = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WoW"] = 100, ["WoWF"] = 70, ["WoWC"] = 60, ["WoWCE"] = 15, ["WoWA"] = 20, ["Pro"] = 50, ["Hero"] = 30, ["WTCG"] = 5, ["Fen"] = 90, ["S2"] = 35, ["S1"] = 2,
        ["W3"] = 30, ["D3"] = 25, ["OSI"] = 30, ["ANBS"] = 10, ["WLBY"] = 40, ["RTRO"] = 2,
    };   // keep in step with BattleNetFolders in GameLibrary.cs

    private string _productsTold = "";

    /// <summary>Tells the parents' activity feed which World of Warcraft versions Battle.net itself knows about on this PC
    /// (its codes and folders, read from its own product.db), so the guessed codes above can be checked against the
    /// real ones. Once per change.</summary>
    private void ReportBattleNetProducts()
    {
        try
        {
            var db = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Battle.net", "Agent", "product.db");
            if (!File.Exists(db)) return;
            var text = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(db));
            var found = Regex.Matches(text, @"wow[a-z_]*|World of Warcraft[\\/]_[a-z_]+_", RegexOptions.IgnoreCase)
                .Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).Take(20).ToList();
            var line = string.Join(", ", found);
            if (line == "" || line == _productsTold) return;
            _productsTold = line;
            events.Add("battlenet_products", line.Length > 290 ? line[..290] : line);
        }
        catch (Exception ex) { log.LogDebug("product.db: {Msg}", ex.Message); }
    }

    /// <summary>Battle.net remembers who signed in, in the kid's Battle.net.config (SavedAccountNames). GUESS at the file and key.</summary>
    private bool BattleNetSignedIn()
    {
        try
        {
            var f = Path.Combine(KidProfile(), "AppData", "Roaming", "Battle.net", "Battle.net.config");
            if (!File.Exists(f)) return false;
            var m = Regex.Match(File.ReadAllText(f), "\"SavedAccountNames\"\\s*:\\s*\"([^\"]*)\"");
            return !m.Success || m.Groups[1].Value.Trim() != "";
        }
        catch { return true; }
    }

    // ------------------------------------------------------------------ Minecraft

    private const string MinecraftPlay = "Press Play in Minecraft", MinecraftInstall = "Press Install in Minecraft";

    /// <summary>The Minecraft Launcher downloads a game only when someone presses Play (Java) or Install (Bedrock) in it,
    /// and only while it is signed in to his Microsoft account. So: open the launcher on his screen (once per attempt,
    /// never over a game), say on his tile what to press, and watch for the game's files.</summary>
    private GameInstallStatus MinecraftGame(Game g, Attempt at, bool wanted, bool installed, bool kidHere, bool gameRunning)
    {
        if (installed)
        {
            if (at.KickedAt is not null) { events.Add("game_installed", $"{g.Title} (Minecraft)"); at.KickedAt = null; }
            return new("installed");
        }
        if (!wanted) return new("not_installed");
        if (!Minecraft.IsEdition(g.LaunchRef)) return new("manual", "The hub doesn't know this Minecraft edition.");
        if (g.LaunchRef.Equals("bedrock", StringComparison.OrdinalIgnoreCase)) return BedrockGame(g, at, kidHere, gameRunning);
        if (LauncherNotReady("minecraft", "The Minecraft Launcher") is { } wait) return wait;
        if (!kidHere) return new("waiting", $"Starts when {_kidName} is signed in on the PC.", Stage: "Waiting for the PC");
        if (!MinecraftSignedIn())
        {
            if (!gameRunning && (at.PromptedAt is null || DateTimeOffset.Now - at.PromptedAt > TimeSpan.FromMinutes(15)) && !MinecraftLauncherRunning())
            {
                at.PromptedAt = DateTimeOffset.Now;
                _nudges.Add((new Nudge($"minecraft_start-{g.Id}-{DateTimeOffset.Now.ToUnixTimeSeconds()}", "minecraft_start"), DateTimeOffset.Now));
                log.LogInformation("opened the Minecraft Launcher on the kid's screen to be signed in");
            }
            return new("needs_signin", $"The Minecraft Launcher is open on {_kidName}'s screen, waiting for a sign-in. Sign in once with {_kidName}'s " +
                "Microsoft account (the one that has Minecraft). After that, Minecraft installs from here.", Stage: "Needs Minecraft sign-in");
        }
        var java = !g.LaunchRef.Equals("bedrock", StringComparison.OrdinalIgnoreCase);
        // The helper restarts with every update (several times a morning on a PC set to update right away), and each
        // fresh start used to open Epic's Install box on his screen again and log the install as started again. The
        // time the box was opened is kept on disk per attempt, so a restart carries on where it was.
        at.KickedAt ??= EpicKicks.Get(g.Id, at.Retry);
        if (at.KickedAt is null)      // once per attempt; "Try again" on the dashboard starts a new attempt
        {
            if (gameRunning) return new("waiting", $"Starts after {_kidName} closes his game, so it doesn't interrupt him.", Stage: "After his game");
            at.KickedAt = DateTimeOffset.Now;
            EpicKicks.Set(g.Id, at.Retry, at.KickedAt.Value);
            if (!MinecraftLauncherRunning())
                _nudges.Add((new Nudge($"minecraft-{g.Id}-{at.Retry}-{DateTimeOffset.Now.ToUnixTimeSeconds()}", "minecraft_start", g.LaunchRef), DateTimeOffset.Now));
            events.Add("game_install_started", $"{g.Title} (Minecraft)");
        }
        if (DateTimeOffset.Now - at.KickedAt > TimeSpan.FromMinutes(30))
            return new("stuck", $"Nobody pressed {(java ? "Play" : "Install")} in the Minecraft Launcher on {_kidName}'s PC. If it says his account doesn't have " +
                $"{g.Title}, it needs buying for his Microsoft account first (or PC Game Pass). Then press Try again.", Stage: "Stuck");
        return new("waiting", $"The Minecraft Launcher was opened on {_kidName}'s screen at {at.KickedAt.Value:h:mm tt}. " +
            (java ? "Pressing Play there once (Minecraft: Java Edition) downloads the game." : "Pressing Install there once (Minecraft for Windows) downloads the game."),
            Stage: java ? MinecraftPlay : MinecraftInstall);
    }

    private const string BedrockStore = "Press Install in the Microsoft Store";

    /// <summary>Minecraft for Windows (Bedrock) comes from the Microsoft Store, not the Minecraft Launcher: the launcher
    /// the PC installs is Mojang's older one, which shows "Incompatible with launcher" for today's Bedrock. So: Xbox Gaming
    /// Services first (the helper installs it), then the Store's own page for the game on his screen, where one press of
    /// Install (signed in to the Store with his Microsoft account) puts it on. The tile then starts it straight away.</summary>
    private GameInstallStatus BedrockGame(Game g, Attempt at, bool kidHere, bool gameRunning)
    {
        if (LauncherNotReady("gamingservices", "Xbox Gaming Services (which Minecraft for Windows needs)") is { } wait) return wait;
        if (!kidHere) return new("waiting", $"Starts when {_kidName} is signed in on the PC.", Stage: "Waiting for the PC");
        // The helper restarts with every update (several times a morning on a PC set to update right away), and each
        // fresh start used to open Epic's Install box on his screen again and log the install as started again. The
        // time the box was opened is kept on disk per attempt, so a restart carries on where it was.
        at.KickedAt ??= EpicKicks.Get(g.Id, at.Retry);
        if (at.KickedAt is null)      // once per attempt; "Try again" on the dashboard starts a new attempt
        {
            if (gameRunning) return new("waiting", $"Starts after {_kidName} closes his game, so it doesn't interrupt him.", Stage: "After his game");
            at.KickedAt = DateTimeOffset.Now;
            EpicKicks.Set(g.Id, at.Retry, at.KickedAt.Value);
            _nudges.Add((new Nudge($"bedrock-{g.Id}-{at.Retry}-{DateTimeOffset.Now.ToUnixTimeSeconds()}", "minecraft_bedrock_store"), DateTimeOffset.Now));
            events.Add("game_install_started", $"{g.Title} (Microsoft Store)");
        }
        if (DateTimeOffset.Now - at.KickedAt > TimeSpan.FromMinutes(30))
            return new("stuck", $"Nobody pressed Install on Minecraft for Windows on {_kidName}'s PC. If it asked \"Do you own this game or app?\", press Sign in " +
                "for the Xbox app on the PCs page and sign in there with the Microsoft account that owns Minecraft. Then press Try again.", Stage: "Stuck");
        return new("waiting", $"The Microsoft Store page for Minecraft for Windows was opened on {_kidName}'s screen at {at.KickedAt.Value:h:mm tt}. " +
            $"Pressing Install there once (signed in to the Store with {_kidName}'s Microsoft account) puts it on.", Stage: BedrockStore);
    }

    private static bool MinecraftLauncherRunning()
    {
        var session = Sessions.ConsoleSessionId;
        var procs = Process.GetProcessesByName("MinecraftLauncher");
        try { return procs.Any(p => { try { return (uint)p.SessionId == session; } catch { return false; } }); }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    /// <summary>The launcher's account list (launcher_accounts*.json in his .minecraft) has at least one account.
    /// No list = never signed in. A list that can't be read = signed in, so a parent isn't sent to the PC for nothing.
    /// GUESS at the file and its "accounts" key.</summary>
    private bool MinecraftSignedIn()
    {
        try
        {
            var dir = Minecraft.GameDir(KidProfile());
            var files = Minecraft.AccountFiles.Select(f => Path.Combine(dir, f)).Where(File.Exists).ToList();
            if (files.Count == 0) return false;
            foreach (var f in files)
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(f));
                if (doc.RootElement.TryGetProperty("accounts", out var a)
                    && a.ValueKind is System.Text.Json.JsonValueKind.Object && a.EnumerateObject().Any()) return true;
            }
            return false;
        }
        catch { return true; }
    }

    // ------------------------------------------------------------------ Epic Games

    private const string EpicPress = "Press Install in Epic";

    private GameInstallStatus EpicGame(Game g, Attempt at, bool wanted, bool kidHere, bool gameRunning)
    {
        var rec = library.EpicInstalls().FirstOrDefault(e => e.AppName.Equals(g.LaunchRef, StringComparison.OrdinalIgnoreCase));
        if (rec is { Complete: true })
        {
            if (at.KickedAt is not null) { events.Add("game_installed", $"{g.Title} (Epic)"); at.KickedAt = null; }
            EnsureAntiCheat(g, rec);
            return new("installed");
        }
        if (rec is not null)
        {
            // The launcher has started it: follow the game's folder against the size its record gives.
            if (DateTimeOffset.Now - at.SizedAt > TimeSpan.FromSeconds(30))
            {
                at.SizedAt = DateTimeOffset.Now;
                var size = Directory.Exists(rec.Folder) ? FolderBytes(rec.Folder) : 0;
                if (size != at.LastSize) { at.LastSize = size; at.SizeSince = DateTimeOffset.Now; }
            }
            var done = Math.Max(at.LastSize, 0);
            var total = rec.Size > done ? rec.Size : 0;
            if (total > 0 && FreeBytes(rec.Folder) is { } free && total - done > free + (512L << 20))
                return new("no_space", $"It needs {Gb(total - done)} more and the PC has {Gb(free)} free. Remove a game he no longer plays, then press Try again.", done, total);
            if (DateTimeOffset.Now - at.SizeSince > StuckAfter && kidHere)
                return new("stuck", "The Epic Games app stopped downloading it. It may be paused there: open Epic Games on the PC and press Resume, or press Try again.", done, total, Stage: "Paused");
            return new("installing", "The Epic Games app is downloading it.", done, total, Stage: "Downloading");
        }
        if (!wanted) return new("not_installed");

        if (LauncherNotReady("epic", "The Epic Games app") is { } wait) return wait;
        if (!kidHere) return new("waiting", $"Starts when {_kidName} is signed in on the PC.", Stage: "Waiting for the PC");
        if (!EpicSignedIn())
        {
            // Open the Epic app on his screen so its sign-in is there for a grown-up: nothing else would start it (Steam
            // is started in the background for its games; Epic was not, so there was no sign-in to find). Once, then
            // again every 15 minutes while it is still signed out, never over a game. Its windows aren't hidden meanwhile.
            if (!gameRunning && (at.PromptedAt is null || DateTimeOffset.Now - at.PromptedAt > TimeSpan.FromMinutes(15)) && !EpicRunning())
            {
                at.PromptedAt = DateTimeOffset.Now;
                _nudges.Add((new Nudge($"epic_start-{g.Id}-{DateTimeOffset.Now.ToUnixTimeSeconds()}", "epic_start"), DateTimeOffset.Now));
                log.LogInformation("opened the Epic Games app on the kid's screen to be signed in");
            }
            return new("needs_signin", $"The Epic Games app is open on {_kidName}'s screen, waiting for a sign-in. Sign in once with {_kidName}'s Epic account and tick Remember me. After that, games install from here.", Stage: "Needs Epic sign-in");
        }
        // The helper restarts with every update (several times a morning on a PC set to update right away), and each
        // fresh start used to open Epic's Install box on his screen again and log the install as started again. The
        // time the box was opened is kept on disk per attempt, so a restart carries on where it was.
        at.KickedAt ??= EpicKicks.Get(g.Id, at.Retry);
        if (at.KickedAt is null)      // once per attempt; "Try again" on the dashboard starts a new attempt
        {
            if (gameRunning) return new("waiting", $"Starts after {_kidName} closes his game, so it doesn't interrupt him.", Stage: "After his game");
            at.KickedAt = DateTimeOffset.Now;
            EpicKicks.Set(g.Id, at.Retry, at.KickedAt.Value);
            _nudges.Add((new Nudge($"epic-{g.Id}-{at.Retry}-{DateTimeOffset.Now.ToUnixTimeSeconds()}", "epic_install", g.LaunchRef), DateTimeOffset.Now));
            events.Add("game_install_started", $"{g.Title} (Epic)");
        }
        // Epic has no way to be told "install this" without someone pressing Install in its own box. The box stays on
        // his screen (the shell doesn't tidy it away), and his tile says what to do.
        if (DateTimeOffset.Now - at.KickedAt > TimeSpan.FromMinutes(30))
            return new("stuck", $"Nobody pressed Install in the Epic Games app on {_kidName}'s PC. If his Epic account doesn't have {g.Title} yet, add it in the Epic store first " +
                "(free games too; an under-13 account needs a parent's OK in Epic's parental controls), then press Try again.", Stage: "Stuck");
        return new("waiting", $"The Epic Games app's Install box was opened on {_kidName}'s screen at {at.KickedAt.Value:h:mm tt}. Pressing Install there once starts the download.", Stage: EpicPress);
    }

    /// <summary>The Epic launcher remembers a signed-in account ("Remember me") in the kid's GameUserSettings.ini,
    /// section [RememberMe], Enable=True with a non-empty Data line. GUESS at the file and keys. Can't tell = signed in,
    /// so a parent isn't sent to the PC for nothing.</summary>
    private static bool EpicRunning()
    {
        var session = Sessions.ConsoleSessionId;
        var procs = Process.GetProcessesByName("EpicGamesLauncher");
        try { return procs.Any(p => { try { return (uint)p.SessionId == session; } catch { return false; } }); }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    private bool EpicSignedIn()
    {
        // The account's library is cached only after someone signed in, so a library means signed in (whatever the
        // ini file says).
        if (Epic.NewInstalled) return Epic.V2SignedIn() ?? true;
        if (library.EpicLibrary().Count > 0) return true;
        try
        {
            var saved = Path.Combine(KidProfile(), "AppData", "Local", "EpicGamesLauncher", "Saved", "Config");
            var files = new[] { "Windows", "WindowsEditor" }.Select(d => Path.Combine(saved, d, "GameUserSettings.ini")).Where(File.Exists).ToList();
            if (files.Count == 0) return false;
            foreach (var f in files)
            {
                var text = File.ReadAllText(f);
                var sec = Regex.Match(text, @"\[RememberMe\](?<body>[^\[]*)", RegexOptions.IgnoreCase);
                if (sec.Success && Regex.IsMatch(sec.Groups["body"].Value, @"^\s*Data\s*=\s*\S{8,}", RegexOptions.Multiline)) return true;
            }
            return false;
        }
        catch { return true; }
    }

    private readonly HashSet<string> _antiCheatDone = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _antiCheatNoted = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Many Epic games (Fortnite, Fall Guys, Rocket League) use Easy Anti-Cheat, whose service needs an admin
    /// to install. The kid's account can't, so the game would ask for an admin password on its first start. The helper
    /// is SYSTEM, so it installs it once per game: EasyAntiCheat_EOS_Setup.exe install PRODUCTID, with the id from the
    /// Settings.json beside it. The launcher also has to be told (<see cref="EpicSetup"/>), or it asks at every start.
    /// Best effort, in the background.</summary>
    private void EnsureAntiCheat(Game g, EpicInstall rec)
    {
        if (!_antiCheatDone.Add(rec.AppName)) { NoteAntiCheat(g, rec); return; }
        _ = Task.Run(async () =>
        {
            try
            {
                if (EpicSetup.SetupIn(rec.Folder) is not { } setup || EpicSetup.IdFor(setup) is not { } id) return;
                if (EpicSetup.Installed(id)) return;
                using var p = Process.Start(new ProcessStartInfo(setup, $"install {id}") { UseShellExecute = false, CreateNoWindow = true })!;
                await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
                log.LogInformation("Easy Anti-Cheat for {Title}: exit {Code}", g.Title, p.ExitCode);
                if (p.ExitCode == 0) events.Add("anticheat_installed", g.Title);
            }
            catch (Exception ex) { log.LogWarning("Easy Anti-Cheat for {Title}: {Msg}", g.Title, ex.Message); }
        });
    }

    /// <summary>Tells the launcher the step is done, as soon as the launcher is closed.</summary>
    private void NoteAntiCheat(Game g, EpicInstall rec)
    {
        if (_antiCheatNoted.Contains(rec.AppName) || EpicSetup.LauncherRunning()) return;
        try
        {
            if (!EpicSetup.MarkDone(rec)) return;
            _antiCheatNoted.Add(rec.AppName);
            log.LogInformation("{Title}: the Epic launcher knows its setup is done", g.Title);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { log.LogDebug("{Title}'s Epic record: {Msg}", g.Title, ex.Message); }
    }

    private GameInstallStatus RemoveEpic(Game g, bool gameRunning)
    {
        var rec = library.EpicInstalls().FirstOrDefault(e => e.AppName.Equals(g.LaunchRef, StringComparison.OrdinalIgnoreCase));
        if (rec is null) return new("not_installed");
        if (gameRunning) return new("removing", $"Comes off after {_kidName} closes his game.", Stage: "After his game");
        // Only a folder the launcher's own record names, and never a whole drive or the Epic games folder itself.
        var folder = rec.Folder;
        var safe = folder.Length > 3 && Path.IsPathFullyQualified(folder)
                   && !folder.TrimEnd('\\').Equals(cfg.EpicGamesRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                   && Path.GetDirectoryName(folder) is { Length: > 3 };
        if (!safe) return new("manual", "Remove it in the Epic Games app on the PC.");
        // The launcher must not be holding its records while they change. GUESS: it copes with a game whose record and
        // folder are gone (it shows Install again), as with a game deleted by hand.
        foreach (var proc in Process.GetProcessesByName("EpicGamesLauncher")) { try { proc.Kill(entireProcessTree: true); } catch { } finally { proc.Dispose(); } }
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            if (rec.V2Id != "") Epic.V2Forget(rec.V2Id);   // the new launcher's records are one shared log: never delete it
            else
            {
                File.Delete(rec.File);
                ForgetEpicInstall(rec.AppName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("could not remove {Title}: {Msg}", g.Title, ex.Message);
            return new("removing", "Some of its files are in use. Trying again in a minute.", Stage: "Removing");
        }
        log.LogInformation("removed Epic game {Title} ({App})", g.Title, g.LaunchRef);
        return new("not_installed");
    }

    /// <summary>Takes the game off the launcher's list of finished installs (LauncherInstalled.dat), so it doesn't
    /// think the game is still there.</summary>
    private void ForgetEpicInstall(string appName)
    {
        try
        {
            if (!File.Exists(Epic.LauncherInstalledDat)) return;
            var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Epic.LauncherInstalledDat));
            if (root?["InstallationList"] is not System.Text.Json.Nodes.JsonArray list) return;
            foreach (var n in list.Where(n => string.Equals((string?)n?["AppName"], appName, StringComparison.OrdinalIgnoreCase)).ToList()) list.Remove(n);
            File.WriteAllText(Epic.LauncherInstalledDat, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { log.LogDebug("LauncherInstalled.dat: {Msg}", ex.Message); }
    }

    // ------------------------------------------------------------------ installer share

    private GameInstallStatus Direct(Game g, Attempt at)
    {
        var setup = string.IsNullOrEmpty(cfg.InstallerShare) ? "" : Path.Combine(cfg.InstallerShare, g.Id.ToString(), "setup.exe");
        if (at.Running is null)
        {
            if (setup == "" || !File.Exists(setup))
                return new("manual", $"Put its installer on the home server as {(cfg.InstallerShare == "" ? "<installer folder>" : cfg.InstallerShare)}\\{g.Id}\\setup.exe, then press Try again.");
            at.Running = Task.Run(async () =>
            {
                var args = File.Exists(setup + ".args") ? await File.ReadAllTextAsync(setup + ".args") : "/S";
                using var p = Process.Start(new ProcessStartInfo(setup, args) { UseShellExecute = false, CreateNoWindow = true })!;
                await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(60));
                return p.ExitCode;
            });
            events.Add("game_install_started", $"{g.Title} (installer)");
        }
        if (!at.Running.IsCompleted) return new("installing", "Running its installer.");
        if (at.Running.IsFaulted) return new("failed", $"Its installer didn't run: {at.Running.Exception?.GetBaseException().Message}");
        return File.Exists(g.LaunchRef) ? new("installed") : new("failed", $"Its installer finished but {Path.GetFileName(g.LaunchRef)} isn't where the hub expects it.");
    }

    // ------------------------------------------------------------------ taking games off

    /// <summary>A parent asked for this game to come off the PC. Steam has to be closed while its files go, so its own
    /// records don't disagree with the disk; Battle.net and installer games are removed from their folders. Never
    /// while a game is running. The game stays approved: Install on the dashboard puts it back.</summary>
    private GameInstallStatus Remove(Game g, Attempt at, bool kidHere, bool gameRunning) => g.Launcher switch
    {
        "steam" => RemoveSteam(g, at, kidHere, gameRunning),
        "battlenet" => RemoveBattleNet(g, gameRunning),
        "epic" => RemoveEpic(g, gameRunning),
        // His worlds live beside the game files, so the PC never deletes them by itself.
        "minecraft" => new("manual", "Minecraft keeps his worlds with the game, so it isn't removed from here. Uninstall it in the Minecraft Launcher on the PC if you're sure."),
        "gamepass" => new("manual", "Game Pass games are removed in the Xbox app on the PC for now."),
        _ => new("manual", "Remove it on the PC from Windows Settings, Apps (it needs a grown-up's sign-in)."),
    };

    [GeneratedRegex(@"^[^\\/:*?""<>|]+$")]
    private static partial Regex PlainFolderName();

    private GameInstallStatus RemoveSteam(Game g, Attempt at, bool kidHere, bool gameRunning)
    {
        var m = library.SteamManifest(g.LaunchRef);
        // Only ever a folder straight inside steamapps\common, named by Steam's own manifest.
        var dir = m is not null && m.InstallDir.Trim() is { Length: > 0 } d && d != "." && d != ".." && PlainFolderName().IsMatch(d)
            ? Path.Combine(library.SteamApps, "common", d) : null;
        if (m is null) return new("not_installed");
        if (gameRunning) return new("removing", $"Comes off after {_kidName} closes his game.", Stage: "After his game");

        if (Process.GetProcessesByName("steam").Length > 0)
        {
            if (!kidHere) return new("removing", $"Comes off the next time {_kidName} is signed in on the PC.", Stage: "Waiting for the PC");
            if (at.KickedAt is null || DateTimeOffset.Now - at.KickedAt > KickGap)
            {
                at.KickedAt = DateTimeOffset.Now;
                _lastSteamKick = DateTimeOffset.Now;
                _nudges.Add((new Nudge($"steam_shutdown-{DateTimeOffset.Now.ToUnixTimeSeconds()}", "steam_shutdown"), DateTimeOffset.Now));
                log.LogInformation("asked the shell to close Steam so {Title} can come off", g.Title);
            }
            return new("removing", "Closing Steam in the background so the game's files can go.", Stage: "Closing Steam");
        }

        try
        {
            File.Delete(m.File);
            if (dir is not null && Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            foreach (var extra in new[] { Path.Combine(library.SteamApps, "downloading", g.LaunchRef), Path.Combine(library.SteamApps, "shadercache", g.LaunchRef) })
                if (Directory.Exists(extra)) Directory.Delete(extra, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("could not remove {Title}: {Msg}", g.Title, ex.Message);
            return new("removing", "Some of its files are in use. Trying again in a minute.", Stage: "Removing");
        }
        log.LogInformation("removed Steam game {Title} ({AppId})", g.Title, g.LaunchRef);
        if (kidHere)   // Steam back in the background, so his other games keep updating
            _nudges.Add((new Nudge($"steam_start-{DateTimeOffset.Now.ToUnixTimeSeconds()}", "steam_start"), DateTimeOffset.Now));
        return new("not_installed");
    }

    private GameInstallStatus RemoveBattleNet(Game g, bool gameRunning)
    {
        var folder = library.BattleNetFolder(g.LaunchRef);
        if (folder is null) return new("manual", "The hub doesn't know where Battle.net put this game. Remove it in Battle.net on the PC.");
        if (!Directory.Exists(folder)) return new("not_installed");
        if (gameRunning) return new("removing", $"Comes off after {_kidName} closes his game.", Stage: "After his game");
        // GUESS: Battle.net copes with a game's folder going away (it shows Install again). Its own uninstaller can't
        // be driven from outside.
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("could not remove {Title}: {Msg}", g.Title, ex.Message);
            return new("removing", "Battle.net is using some of its files. Trying again in a minute; closing Battle.net on the PC lets it finish.", Stage: "Removing");
        }
        log.LogInformation("removed Battle.net game {Title} ({Code})", g.Title, g.LaunchRef);
        return new("not_installed");
    }

    // ------------------------------------------------------------------ which Steam account

    [GeneratedRegex("\"(7656\\d{13})\"\\s*\\{([^{}]*)\\}")]
    private static partial Regex LoginUser();

    /// <summary>The Steam account signed in on this PC (or the one Steam signs in by itself): its SteamID64, display
    /// name and sign-in name, read from Steam's loginusers.vdf. The hub uses it to read which games the account owns.</summary>
    public SteamAccount? SteamAccountHere()
    {
        try
        {
            var f = Path.Combine(cfg.SteamPath, "config", "loginusers.vdf");
            if (!File.Exists(f)) return null;
            var users = LoginUser().Matches(File.ReadAllText(f)).Select(m => (Id: m.Groups[1].Value, Fields: AcfFields(m.Groups[2].Value))).ToList();
            if (users.Count == 0) return null;
            // Prefer the account signed in right now, then the one Steam last used.
            string? active = null;
            if (KidSid() is { } sid)
            {
                using var k = Registry.Users.OpenSubKey($@"{sid}\Software\Valve\Steam\ActiveProcess");
                if (k?.GetValue("ActiveUser") is int id && id != 0) active = (76561197960265728L + (uint)id).ToString();
            }
            var u = users.FirstOrDefault(x => x.Id == active);
            if (u.Id is null) u = users.FirstOrDefault(x => x.Fields.GetValueOrDefault("MostRecent") == "1");
            if (u.Id is null) u = users[0];
            return new(u.Id, u.Fields.GetValueOrDefault("PersonaName") ?? "", u.Fields.GetValueOrDefault("AccountName") ?? "");
        }
        catch { return null; }
    }

    [GeneratedRegex("\"(\\w+)\"\\s+\"([^\"]*)\"")]
    private static partial Regex VdfPair();

    private static Dictionary<string, string> AcfFields(string block) =>
        VdfPair().Matches(block).GroupBy(m => m.Groups[1].Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Groups[2].Value, StringComparer.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ shared

    /// <summary>The store app itself isn't on the PC yet: the game waits for it (AppInstaller is putting it on).</summary>
    private GameInstallStatus? LauncherNotReady(string app, string name)
    {
        var st = apps.Status.GetValueOrDefault(app);
        if (st?.State == "installed") return null;
        if (app == "steam" && File.Exists(Path.Combine(cfg.SteamPath, "steam.exe")) && st is null) return null;
        if (app == "battlenet" && File.Exists(cfg.BattleNetPath) && st is null) return null;
        if (app == "epic" && Epic.LauncherInstalled && st is null) return null;
        // The old launcher still plays Java while the Store one is coming (or if it won't come by itself).
        if (app == "minecraft" && Minecraft.LauncherInstalled && (st is null || Minecraft.OldLauncherInstalled)) return null;
        if (app == "gamingservices" && Minecraft.GamingServicesReady() && st is null) return null;
        return new("waiting", st?.State == "failed" ? $"{name} isn't on this PC and wouldn't install by itself." : $"{name} is being put on this PC first.");
    }

    /// <summary>What the helper can see about Steam on this PC, for a "Check the PC" report: Steam's own files and log
    /// lines (no passwords are in them), each game manifest, and who is signed in. Nothing here changes anything.</summary>
    public Dictionary<string, object?> SteamReport()
    {
        static string[] Tail(string file, int n)
        {
            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length > 400_000) fs.Seek(-400_000, SeekOrigin.End);
                using var r = new StreamReader(fs);
                var q = new Queue<string>();
                while (r.ReadLine() is { } line) { q.Enqueue(line.Length > 300 ? line[..300] : line); if (q.Count > n) q.Dequeue(); }
                return [.. q];
            }
            catch (Exception ex) { return [$"(can't read: {ex.GetType().Name})"]; }
        }
        static string Small(string file, int max = 6000)
        {
            try { var t = File.ReadAllText(file); return t.Length > max ? t[..max] : t; }
            catch (Exception ex) { return $"(can't read: {ex.GetType().Name})"; }
        }
        var steamapps = library.SteamApps;
        var manifests = new List<object>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(steamapps, "appmanifest_*.acf").Take(60))
                manifests.Add(new { file = Path.GetFileName(f), modified = File.GetLastWriteTime(f), text = Small(f, 2500) });
        }
        catch (Exception ex) { manifests.Add(new { error = ex.Message }); }
        string[] Dir(string d)
        {
            try { return Directory.Exists(d) ? Directory.EnumerateFileSystemEntries(d).Take(60).Select(Path.GetFileName).Select(x => x ?? "").ToArray() : ["(none)"]; }
            catch (Exception ex) { return [$"(can't list: {ex.GetType().Name})"]; }
        }
        object? hkcu = null;
        try
        {
            if (KidSid() is { } sid)
            {
                using var k = Registry.Users.OpenSubKey($@"{sid}\Software\Valve\Steam");
                using var a = Registry.Users.OpenSubKey($@"{sid}\Software\Valve\Steam\ActiveProcess");
                hkcu = k is null ? "(kid's registry not loaded or no Steam key)" : new
                {
                    auto_login_user = k.GetValue("AutoLoginUser") as string,
                    remember_password = k.GetValue("RememberPassword"),
                    active_user = a?.GetValue("ActiveUser"),
                    active_pid = a?.GetValue("pid"),
                };
            }
        }
        catch (Exception ex) { hkcu = ex.Message; }
        var procs = new List<object>();
        foreach (var name in new[] { "steam", "steamwebhelper", "steamservice" })
            foreach (var p in Process.GetProcessesByName(name))
                using (p) { try { procs.Add(new { name, session = p.SessionId, started = p.StartTime }); } catch { procs.Add(new { name }); } }
        return new()
        {
            ["path"] = cfg.SteamPath,
            ["exe"] = File.Exists(Path.Combine(cfg.SteamPath, "steam.exe")),
            ["processes"] = procs,
            ["running_in_kid_session"] = SteamRunning(),
            ["ever_signed_in"] = SteamEverSignedIn(),
            ["signed_in_now"] = SteamSignedInNow(),
            ["kid_registry"] = hkcu,
            ["loginusers"] = Small(Path.Combine(cfg.SteamPath, "config", "loginusers.vdf"), 3000),
            ["libraryfolders"] = Small(Path.Combine(steamapps, "libraryfolders.vdf"), 3000),
            ["manifests"] = manifests,
            ["common"] = Dir(Path.Combine(steamapps, "common")),
            ["downloading"] = Dir(Path.Combine(steamapps, "downloading")),
            ["content_log"] = Tail(SteamLog, 150),
            ["bootstrap_log"] = Tail(Path.Combine(cfg.SteamPath, "logs", "bootstrap_log.txt"), 30),
            ["connection_log"] = Tail(Path.Combine(cfg.SteamPath, "logs", "connection_log.txt"), 30),
            // Whether Steam ever actually got signed in to Valve's servers: loginusers.vdf only says an account was
            // remembered. "[Logged On" / "[U:1:0]" (account 0 = nobody) and the logon replies tell the real story.
            ["logon_lines"] = Tail(Path.Combine(cfg.SteamPath, "logs", "connection_log.txt"), 4000)
                .Where(l => l.Contains("LogOnResponse", StringComparison.OrdinalIgnoreCase) || l.Contains("[Logged On", StringComparison.OrdinalIgnoreCase)
                            || l.Contains("Logging on", StringComparison.OrdinalIgnoreCase) || l.Contains("LogOff", StringComparison.OrdinalIgnoreCase))
                .TakeLast(25).ToArray(),
        };
    }

    /// <summary>The helper's own view of each attempt, for a "Check the PC" report.</summary>
    public object AttemptsReport()
    {
        lock (_gate)
            return new
            {
                status = _status.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
                attempts = _attempts.ToDictionary(kv => kv.Key.ToString(), kv => new
                {
                    kv.Value.Retry, kv.Value.Started, kv.Value.ManifestWritten, kv.Value.NeedsKick, kv.Value.KickedAt,
                    kv.Value.Restarted, kv.Value.PromptedAt, kv.Value.LogOffset,
                }),
                nudges = _nudges.Select(n => new { n.Nudge.Id, n.Nudge.Kind, n.Nudge.Arg, n.At }).ToList(),
                last_steam_kick = _lastSteamKick,
                steam_seen_since = _steamSeenSince,
            };
    }

    private string? _sid;
    private string? KidSid()
    {
        if (_sid is not null) return _sid;
        try { return _sid = ((SecurityIdentifier)new NTAccount(cfg.KidUser).Translate(typeof(SecurityIdentifier))).Value; }
        catch { return null; }
    }

    private string KidProfile() => library.KidProfile();

    public string KidProfileDir() => library.KidProfile();

    private static long? FreeBytes(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace; } catch { return null; }
    }

    private static long FolderBytes(string folder)
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Sum(f => { try { return f.Length; } catch { return 0L; } });
        }
        catch { return 0; }
    }

    private static string Gb(long bytes) => $"{bytes / (double)(1L << 30):0.#} GB";
}

/// <summary>When Epic's Install box was opened for each game and attempt (game id and retry number), kept in
/// C:\ProgramData\KidsPc\epic-installs.json so a helper restart doesn't open it on the kid's screen again.</summary>
internal static class EpicKicks
{
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "KidsPc", "epic-installs.json");
    private static Dictionary<string, DateTimeOffset>? _map;

    private static Dictionary<string, DateTimeOffset> Map()
    {
        if (_map is not null) return _map;
        try { _map = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(FilePath)) ?? []; }
        catch { _map = []; }
        return _map;
    }

    public static DateTimeOffset? Get(int gameId, int retry)
    {
        lock (Gate) return Map().TryGetValue($"{gameId}:{retry}", out var at) && DateTimeOffset.Now - at < TimeSpan.FromDays(7) ? at : null;
    }

    public static void Set(int gameId, int retry, DateTimeOffset at)
    {
        lock (Gate)
        {
            var m = Map();
            foreach (var k in m.Where(kv => DateTimeOffset.Now - kv.Value > TimeSpan.FromDays(7)).Select(kv => kv.Key).ToList()) m.Remove(k);
            m[$"{gameId}:{retry}"] = at;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, System.Text.Json.JsonSerializer.Serialize(m));
            }
            catch { /* best effort: at worst the box opens once more after a restart */ }
        }
    }
}
