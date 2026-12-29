using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Management;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// Turns Windows' administrator password box into a yes or no on a parent's phone.
///
/// When the box comes up on the kid's screen, this reads which program is asking (<see cref="ConsentBox"/>), tells the
/// hub, and closes the box. The parents get an alert with Yes and No. On a yes the hub sends the command "run_admin", and
/// this starts exactly that program with administrator rights (<see cref="ElevatedStart"/>), after checking that the file
/// is still the one that asked. The kid's account stays a standard one, and no password is typed or sent anywhere.
///
/// The box is left alone when the hub can't be reached, when the question can't be read, and while a parent has the
/// Windows desktop open on his account: then someone is at the PC and can type the password as before.
///
/// A game whose launcher always needs these rights (<see cref="AskForAdmin"/>) never brings the box up: its start is
/// caught here, and the launcher is started again with the rights once a parent said yes.
/// </summary>
public sealed class AdminRequests(HttpClient http, DeviceConfig cfg, StateCache cache, EventQueue events, ILogger<AdminRequests> log, GameLibrary? library = null) : BackgroundService
{
    private sealed record Ask(string Exe, string Args, string Sha256, string Program);
    private sealed record Answer(int Id, string State);
    private sealed record Seen(DateTimeOffset At, string Game, string Program, string Outcome, string[] JustStarted);

    private readonly ConcurrentDictionary<int, Ask> _asks = new();   // the request's number on the hub -> what to run
    private readonly List<Seen> _seen = [];
    private int _lastPid;

    // ---- programs a parent let run, and what they started: the lockdown doesn't close these

    private static readonly ConcurrentDictionary<int, byte> Own = new();
    private static DateTimeOffset _ownSince = DateTimeOffset.MinValue, _ownChecked = DateTimeOffset.MinValue;

    public static bool Started(int pid) => Own.ContainsKey(pid);

    /// <summary>Installers hand over to other programs, some started from a temporary folder. Looks every second at first,
    /// then every ten, because an approved game can run for hours.</summary>
    private static void FollowOwn()
    {
        if (Own.IsEmpty) return;
        var gap = DateTimeOffset.Now - _ownSince < TimeSpan.FromMinutes(10) ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(10);
        if (DateTimeOffset.Now - _ownChecked < gap) return;
        _ownChecked = DateTimeOffset.Now;
        using var searcher = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId FROM Win32_Process");
        var parentOf = searcher.Get().Cast<ManagementObject>().ToDictionary(m => Convert.ToInt32(m["ProcessId"]), m => Convert.ToInt32(m["ParentProcessId"]));
        bool added;
        do
        {
            added = false;
            foreach (var (pid, parent) in parentOf)
                if (Own.ContainsKey(parent) && Own.TryAdd(pid, 0)) added = true;
        } while (added);
        foreach (var gone in Own.Keys.Where(p => !parentOf.ContainsKey(p))) Own.TryRemove(gone, out _);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                FollowOwn();
                if (Sessions.KidIsAtConsole(cfg.KidUser))
                {
                    await SwapAsync((int)Sessions.ConsoleSessionId, ct);
                    await LookAsync(Sessions.ConsoleSessionId, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning("administrator box: {Msg}", ex.Message); }
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    /// <summary>The game's launcher just came up with his ordinary rights: close it, and start it with administrator rights
    /// if a parent allows that every time. Otherwise ask them; their yes starts it.</summary>
    private async Task SwapAsync(int session, CancellationToken ct)
    {
        foreach (var p in Process.GetProcessesByName(AskForAdmin.ProcessName))
        {
            using (p)
            {
                AdminWish wish;
                try
                {
                    if (p.SessionId != session || Own.ContainsKey(p.Id) || IsElevated(p)) continue;
                    if (p.MainModule?.FileName is not { } exe || !AskForAdmin.IsLauncher(exe)) continue;
                    if (ConsentBox.Split(exe, ConsentBox.CommandLine(p.Id)) is not { } w) continue;
                    wish = w;
                    p.Kill();
                    p.WaitForExit(5000);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { continue; }   // it ended by itself
                var outcome = await DecideAsync(wish, ownGame: true, () => { }, ct);
                if (outcome.StartsWith(Left, StringComparison.Ordinal))
                {
                    outcome = "not started" + outcome[Left.Length..];
                    Tell(int.MaxValue - 1, "That game can't start right now: this PC can't reach the home server. Try again in a minute.");
                }
                lock (_seen) _seen.Add(new(DateTimeOffset.Now, PcHealth.CurrentGame, wish.Exe, outcome, []));
                log.LogInformation("{Exe} needs an administrator: {Outcome}", wish.Exe, outcome);
            }
        }
    }

    private async Task LookAsync(uint session, CancellationToken ct)
    {
        using var box = ConsentBox.On(session);
        if (box is null || box.Id == _lastPid) return;
        _lastPid = box.Id;
        var just = JustStarted((int)session);
        var wish = ConsentBox.Read(box.Id);
        var outcome = await HandleAsync(box, wish, ct);
        lock (_seen)
        {
            _seen.Add(new(DateTimeOffset.Now, PcHealth.CurrentGame, wish?.Exe ?? "", outcome, just));
            while (_seen.Count > 20) _seen.RemoveAt(0);
        }
        log.LogInformation("Windows asked for an administrator for {Exe}: {Outcome}", wish?.Exe ?? "something it doesn't name", outcome);
    }

    private async Task<string> HandleAsync(Process box, AdminWish? wish, CancellationToken ct)
    {
        if (wish is null) return "left on the screen: can't tell which program it is";
        if (DesktopMode.On) return "left on the screen: a parent is using the Windows desktop";
        if (GameLibrary.IsEscapeTool(wish.Exe))
        {
            Close(box);
            events.Add("tool_blocked", Path.GetFileNameWithoutExtension(wish.Exe) + " (as administrator)");
            return "closed: one of Windows' own tools";
        }
        if (EpicAlreadyDone(wish) is { } game)
        {
            Close(box);
            return game;
        }
        return await DecideAsync(wish, ownGame: false, () => Close(box), ct);
    }

    /// <summary>The Epic launcher wants to install Easy Anti-Cheat for a game that has it already. No parent has to decide
    /// that, and their yes wouldn't help: the launcher only sees its own box closed. It is told that the step is done
    /// (<see cref="EpicSetup"/>), for which it has to be closed; he opens the game again. Null: not that, so ask.</summary>
    private string? EpicAlreadyDone(AdminWish wish)
    {
        if (library is null || !Path.GetFileName(wish.Exe).Equals(EpicSetup.SetupExe, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            if (EpicSetup.IdIn(wish.Args) is not { } id || !EpicSetup.Installed(id)) return null;
            var rec = library.EpicInstalls().FirstOrDefault(e => wish.Exe.StartsWith(e.Folder + "\\", StringComparison.OrdinalIgnoreCase));
            if (rec is null) return null;
            foreach (var p in Process.GetProcessesByName("EpicGamesLauncher")) using (p) { p.Kill(entireProcessTree: true); p.WaitForExit(5000); }
            if (!EpicSetup.MarkDone(rec)) return null;
            Tell(EpicReady, "Your game is ready now. Open it again.");
            return "closed: Easy Anti-Cheat was installed already, and the Epic launcher knows it now";
        }
        catch (Exception ex) { log.LogWarning("Epic's setup step: {Msg}", ex.Message); return null; }
    }

    private const int EpicReady = int.MaxValue;
    private const string Left = "left on the screen";

    private async Task<string> DecideAsync(AdminWish wish, bool ownGame, Action close, CancellationToken ct)
    {
        if (wish.Args.Length > 4000) return "left on the screen: its options are too long to show a parent";
        var ask = new Ask(wish.Exe, wish.Args, Hash(wish.Exe), NameOf(wish.Exe));
        Answer? answer;
        try
        {
            var r = await http.PostAsJsonAsync("/api/device/admin-asks", new
            {
                computer = Environment.MachineName, program = ask.Program, path = ask.Exe, args = ask.Args, sha256 = ask.Sha256,
                publisher = Publisher(ask.Exe), game = PcHealth.CurrentGame, own_game = ownGame,
            }, ct);
            if (!r.IsSuccessStatusCode) return $"left on the screen: the hub answered {(int)r.StatusCode}";
            answer = await r.Content.ReadFromJsonAsync<Answer>(Json.Options, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { return "left on the screen: the hub can't be reached"; }
        if (answer is null) return "left on the screen: the hub gave no answer";

        close();
        _asks[answer.Id] = ask;
        switch (answer.State)
        {
            case "approved":
                var (ok, said) = Run(answer.Id);
                return ok ? "ran: a parent allows it every time" : $"allowed every time, but {said}";
            case "declined":
                Tell(answer.Id, $"{ask.Program} still isn't allowed to run on this PC.");
                return "closed: a parent said no a moment ago";
            default:
                Tell(answer.Id, $"{ask.Program} needs a grown-up's OK. Mom and Dad just got a message about it.");
                return "sent to the parents";
        }
    }

    /// <summary>A parent said yes: start it. Called for the hub's "run_admin" command.</summary>
    public (bool Ok, string Result) Run(int id)
    {
        if (!_asks.TryGetValue(id, out var ask)) return Failed("the program", "the PC restarted since it asked. Open the game again");
        if (!Sessions.KidIsAtConsole(cfg.KidUser)) return Failed(ask.Program, "he isn't signed in now. Open the game again when he is");
        try
        {
            // Held open while it is checked and started, so the file can't be swapped in between.
            using var held = new FileStream(ask.Exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (Convert.ToHexString(SHA256.HashData(held)).ToLowerInvariant() != ask.Sha256) return Failed(ask.Program, "the file changed since it asked");
            var pid = ElevatedStart.Start(Sessions.ConsoleSessionId, cfg.KidUser, ask.Exe, ask.Args, Path.GetDirectoryName(ask.Exe));
            Own[pid] = 0;
            _ownSince = DateTimeOffset.Now;
            _asks.TryRemove(id, out _);
            Untell(id);   // "needs a grown-up's OK" is answered
            events.Add("admin_ran", ask.Program);
            log.LogInformation("started {Exe} as administrator (process {Pid})", ask.Exe, pid);
            return (true, "running");
        }
        catch (Exception ex) { return Failed(ask.Program, ex.Message); }
    }

    private (bool, string) Failed(string program, string why)
    {
        events.Add("admin_failed", $"{program}: {why}");
        return (false, why);
    }

    /// <summary>Windows takes the box's exit code for the answer. 1223 is what it gives when someone presses No, which programs
    /// take quietly. Killed the ordinary way (-1), the program that asked shows "This operation has been cancelled due to
    /// restrictions in effect on this computer". Never 0: that would be a yes.</summary>
    private static void Close(Process box)
    {
        const uint terminate = 1, cancelled = 1223;
        var h = OpenProcess(terminate, false, box.Id);
        if (h == IntPtr.Zero) return;       // answered or timed out by itself
        try { TerminateProcess(h, cancelled); } finally { CloseHandle(h); }
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TerminateProcess(IntPtr process, uint code);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int kind, out int value, int length, out int needed);

    /// <summary>Whether it has administrator rights already: the copy started here, or one that copy started.</summary>
    private static bool IsElevated(Process p)
    {
        const uint query = 8;
        const int tokenElevation = 20;
        if (!OpenProcessToken(p.Handle, query, out var token)) throw new Win32Exception();
        try { return GetTokenInformation(token, tokenElevation, out var on, sizeof(int), out _) ? on != 0 : throw new Win32Exception(); }
        finally { CloseHandle(token); }
    }

    private readonly ConcurrentDictionary<int, int> _told = new();   // what a message is about (a request's number) -> the message's
    private int _message = -Random.Shared.Next(1, 1_000_000_000);

    /// <summary>One message per subject: a newer one takes the place of the older. Each has a number of its own, so it shows
    /// even when he pressed OK on the last one. Negative: they must not clash with the parents' own messages, which are
    /// numbered by the hub.</summary>
    private void Tell(int subject, string text)
    {
        Untell(subject);
        var id = Interlocked.Decrement(ref _message);
        _told[subject] = id;
        cache.AddMessage(new ParentMessage(id, "This PC", text, DateTimeOffset.Now));
    }

    private void Untell(int subject) { if (_told.TryRemove(subject, out var id)) cache.RemoveMessage(id); }

    private static string Hash(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static string NameOf(string exe)
    {
        var said = "";
        try { said = FileVersionInfo.GetVersionInfo(exe).FileDescription?.Trim() ?? ""; } catch { }
        var file = Path.GetFileName(exe);
        var name = said == "" ? file : $"{said} ({file})";
        return name.Length > 120 ? file[..Math.Min(120, file.Length)] : name;
    }

    /// <summary>Who signed it, when Windows finds the signature valid. "" otherwise. The path goes in as base64, so nothing
    /// in a file's name can be read as part of the command.</summary>
    internal static string Publisher(string exe)
    {
        try
        {
            var path = Convert.ToBase64String(Encoding.Unicode.GetBytes(exe));
            var (code, name) = PcHealth.Run("powershell.exe", "-NoProfile -NonInteractive -Command \"$s = Get-AuthenticodeSignature -LiteralPath " +
                $"([Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('{path}'))); " +
                "if ($s.Status -eq 'Valid') { $s.SignerCertificate.GetNameInfo('SimpleName', $false) }\"", 15_000);
            name = name.Trim();
            return code == 0 && !name.Contains('\n') ? name[..Math.Min(120, name.Length)] : "";
        }
        catch { return ""; }
    }

    private static string[] JustStarted(int session)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try { if (p.SessionId == session && DateTime.Now - p.StartTime < TimeSpan.FromMinutes(1)) names.Add(p.ProcessName); }
                catch { /* gone already, or Windows' own */ }
            }
        }
        return names.ToArray();
    }

    /// <summary>For "Check the PC": the last boxes, what each was about and what became of it.</summary>
    public object Report() { lock (_seen) return _seen.ToList(); }
}
