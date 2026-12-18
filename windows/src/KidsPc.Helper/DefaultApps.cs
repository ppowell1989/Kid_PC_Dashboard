using System.Diagnostics;
using System.Management;
using System.Security.Principal;
using System.Text.RegularExpressions;
using KidsPc.Shared;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// Links, web pages and PDFs open in the kid's managed Chrome, never in Edge (which the lockdown closes on sight, so a
/// sign-in pop-up from Epic, a "view in browser" link in Steam or a game's help link used to just vanish).
///
/// Windows does not let a program simply set the default browser any more: the UserChoice keys for http, https and
/// .pdf are guarded by Microsoft's UserChoice Protection Driver (UCPD) and carry a hash, and Windows' own "default
/// associations" policy file is applied by Explorer at sign-in, which never runs under the kid screen. So this works
/// in three layers, strongest last:
///  1. The default associations policy file (Chrome for http, https, .htm, .html, .pdf, ...). Windows applies it
///     whenever Explorer starts for an account, so it holds if Windows ever does, and costs nothing.
///  2. The kid's own file and link classes point at Chrome. Windows uses these when he has no UserChoice yet, which is
///     the case for an account that has only ever run the kid screen.
///  3. Edge catcher: when Edge starts in the kid's session anyway, its command line is read, Edge is closed, and the
///     same link or file opens in Chrome on his screen. This one does not depend on anything Windows decides.
/// Chrome's own "make me the default" banner is turned off by policy, because its button opens Windows Settings.
/// Only the kid's account is touched; a parent's sign-in keeps whatever defaults it has.
/// </summary>
public sealed partial class DefaultApps(DeviceConfig cfg, ILogger<DefaultApps> log) : BackgroundService
{
    public const string ChromeExe = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
    private const string ChromeProgId = "ChromeHTML";
    private static readonly string XmlPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "KidsPc", "default-apps.xml");
    private const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\System";

    /// <summary>What Chrome takes over: web links and the file types a browser shows.</summary>
    public static readonly string[] Protocols = ["http", "https"];
    public static readonly string[] Extensions = [".htm", ".html", ".shtml", ".xht", ".xhtml", ".pdf"];

    private readonly object _gate = new();
    private readonly Dictionary<int, DateTimeOffset> _handled = [];
    private readonly List<object> _recent = [];
    private string? _lastOpened;
    private DateTimeOffset _lastOpenedAt;
    private string _watcher = "not started";

    /// <summary>Set by the enforcer each pass: while the kid is locked out, Edge is closed but nothing opens in Chrome.</summary>
    public bool Locked { get; set; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), ct);
        try { WriteMachinePolicy(); }
        catch (Exception ex) { log.LogWarning("default apps: could not write the machine policy: {Msg}", ex.Message); }

        // Edge catcher: Windows tells us the moment any msedge.exe starts, before it has drawn a window.
        // If the event feed fails, the enforcer's regular pass still hands Edge to Catch().
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Process start traces are instant; if Windows refuses them, a one-second poll of new processes works too.
                // Both are SELECT *: a property list in an event query is refused with "Invalid parameter" (seen on both PCs).
                ManagementEventWatcher watcher;
                try
                {
                    watcher = new ManagementEventWatcher(new ManagementScope(@"\\.\root\CIMV2"),
                        new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace WHERE ProcessName = 'msedge.exe'"));
                    watcher.EventArrived += (_, e) => OnStarted(e.NewEvent["ProcessID"], e.NewEvent["SessionID"]);
                    watcher.Start();
                    _watcher = "on (start trace)";
                }
                catch (Exception traceEx)
                {
                    log.LogInformation("default apps: start trace refused ({Msg}); watching new processes instead", traceEx.Message);
                    watcher = new ManagementEventWatcher(new ManagementScope(@"\\.\root\CIMV2"), new WqlEventQuery(
                        "SELECT * FROM __InstanceCreationEvent WITHIN 1 WHERE TargetInstance ISA 'Win32_Process' AND TargetInstance.Name = 'msedge.exe'"));
                    watcher.EventArrived += (_, e) =>
                    {
                        if (e.NewEvent["TargetInstance"] is ManagementBaseObject t) OnStarted(t["ProcessId"], t["SessionId"]);
                    };
                    watcher.Start();
                    _watcher = "on (new-process watch)";
                }
                log.LogInformation("default apps: Edge catcher {State}", _watcher);
                using (watcher) await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _watcher = $"failed: {ex.Message}";
                log.LogWarning("default apps: Edge catcher stopped ({Msg}); trying again in a minute", ex.Message);
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
            }
        }
    }

    private void OnStarted(object? pidValue, object? sessionValue)
    {
        try
        {
            var pid = Convert.ToInt32(pidValue);
            var session = Convert.ToUInt32(sessionValue);
            if (session == Sessions.ConsoleSessionId && Sessions.KidIsAtConsole(cfg.KidUser)) Catch(pid);
        }
        catch (Exception ex) { log.LogDebug("edge event: {Msg}", ex.Message); }
    }

    // ------------------------------------------------------------------------------------------------ layer 1

    private void WriteMachinePolicy()
    {
        var lines = new List<string> { "<?xml version=\"1.0\" encoding=\"UTF-8\"?>", "<DefaultAssociations>" };
        foreach (var p in Protocols)
            lines.Add($"  <Association Identifier=\"{p}\" ProgId=\"{ChromeProgId}\" ApplicationName=\"Google Chrome\" />");
        foreach (var e in Extensions)
            lines.Add($"  <Association Identifier=\"{e}\" ProgId=\"{ChromeProgId}\" ApplicationName=\"Google Chrome\" />");
        lines.Add("</DefaultAssociations>");
        var xml = string.Join("\r\n", lines) + "\r\n";
        Directory.CreateDirectory(Path.GetDirectoryName(XmlPath)!);
        if (!File.Exists(XmlPath) || File.ReadAllText(XmlPath) != xml) File.WriteAllText(XmlPath, xml);

        using var k = Registry.LocalMachine.CreateSubKey(PolicyKey, writable: true);
        if (k.GetValue("DefaultAssociationsConfiguration") as string != XmlPath)
            k.SetValue("DefaultAssociationsConfiguration", XmlPath, RegistryValueKind.String);

        // Chrome's "Chrome isn't your default browser" bar: its button opens Windows Settings, which the kid can't use.
        using var chrome = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Google\Chrome", writable: true);
        if (chrome.GetValue("DefaultBrowserSettingEnabled") is not int v || v != 0)
            chrome.SetValue("DefaultBrowserSettingEnabled", 0, RegistryValueKind.DWord);
    }

    // ------------------------------------------------------------------------------------------------ layer 2

    /// <summary>Called from the kid's settings pass while he is signed in (his registry is only loaded then).
    /// Returns the names it had to put back, for the "settings restored" line.</summary>
    public IEnumerable<string> KeepKidClasses(RegistryKey hive)
    {
        if (!File.Exists(ChromeExe)) yield break;
        var open = $"\"{ChromeExe}\" --single-argument %1";
        foreach (var p in Protocols)
        {
            using var cmd = hive.CreateSubKey($@"Software\Classes\{p}\shell\open\command", writable: true);
            if (cmd.GetValue("") as string == open) continue;
            using (var root = hive.CreateSubKey($@"Software\Classes\{p}", writable: true))
            {
                root.SetValue("", $"URL:{p.ToUpperInvariant()} Protocol");
                root.SetValue("URL Protocol", "");
            }
            cmd.SetValue("", open);
            yield return p;
        }
        foreach (var e in Extensions)
        {
            using var ext = hive.CreateSubKey($@"Software\Classes\{e}", writable: true);
            if (ext.GetValue("") as string == ChromeProgId) continue;
            ext.SetValue("", ChromeProgId);
            using var with = hive.CreateSubKey($@"Software\Classes\{e}\OpenWithProgids", writable: true);
            with.SetValue(ChromeProgId, Array.Empty<byte>(), RegistryValueKind.None);
            yield return e;
        }
    }

    // ------------------------------------------------------------------------------------------------ layer 3

    /// <summary>Edge started in the kid's session: close it and open what it was given in Chrome instead.
    /// Safe to call twice for the same process (the event feed and the enforcer's pass both may).</summary>
    public void Catch(int pid)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.Now;
            foreach (var old in _handled.Where(kv => now - kv.Value > TimeSpan.FromMinutes(5)).Select(kv => kv.Key).ToList()) _handled.Remove(old);
            if (!_handled.TryAdd(pid, now)) return;
        }
        string? commandLine = null;
        try
        {
            using var s = new ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {pid}");
            foreach (ManagementObject mo in s.Get()) commandLine = mo["CommandLine"] as string;
        }
        catch (Exception ex) { log.LogDebug("edge {Pid}: no command line ({Msg})", pid, ex.Message); }

        // Edge's own helper processes (renderers, GPU, crashpad) carry --type=; only the first one carries the link.
        if (commandLine is not null && commandLine.Contains("--type=", StringComparison.OrdinalIgnoreCase)) { Kill(pid); return; }
        Kill(pid);

        var target = commandLine is null ? null : TargetOf(commandLine);
        string outcome;
        if (target is null) outcome = "closed (no link)";
        else if (Locked) outcome = "closed (time is up)";
        else if (!File.Exists(ChromeExe)) outcome = "closed (Chrome not installed)";
        else
        {
            lock (_gate)
            {
                // Edge can be started twice for one click (a stub and the real one); open the page once.
                if (target == _lastOpened && DateTimeOffset.Now - _lastOpenedAt < TimeSpan.FromSeconds(5)) return;
                _lastOpened = target;
                _lastOpenedAt = DateTimeOffset.Now;
            }
            try
            {
                Sessions.StartAs(Sessions.ConsoleSessionId, ChromeExe, $"--single-argument {target}");
                outcome = "opened in Chrome";
            }
            catch (Exception ex) { outcome = $"Chrome would not start: {ex.Message}"; }
        }
        log.LogInformation("Edge started on the kid's screen ({Target}): {Outcome}", target ?? "nothing to open", outcome);
        lock (_gate)
        {
            _recent.Insert(0, new { at = DateTimeOffset.Now, target, outcome });
            if (_recent.Count > 10) _recent.RemoveAt(_recent.Count - 1);
        }
    }

    private static void Kill(int pid)
    {
        try { using var p = Process.GetProcessById(pid); p.Kill(entireProcessTree: true); }
        catch { /* already gone */ }
    }

    [GeneratedRegex(@"(?:microsoft-edge:)?(https?://[^\s""]+)", RegexOptions.IgnoreCase)]
    private static partial Regex WebLink();

    [GeneratedRegex(@"[?&]url=([^&\s""]+)", RegexOptions.IgnoreCase)]
    private static partial Regex EdgeUrlParam();

    [GeneratedRegex(@"""?([A-Za-z]:\\[^""]+?\.(?:pdf|html?|shtml|xht|xhtml|svg|txt))""?(?:\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex LocalFile();

    /// <summary>The link or file an Edge command line was asked to open, quoted for Chrome's command line; null for
    /// none (Edge starting by itself, e.g. its start-up boost).</summary>
    public static string? TargetOf(string commandLine)
    {
        // microsoft-edge:?launchContext1=...&url=https%3A%2F%2F... (Windows search, widgets, some apps)
        var edgeLink = commandLine.IndexOf("microsoft-edge:", StringComparison.OrdinalIgnoreCase);
        if (edgeLink >= 0 && EdgeUrlParam().Match(commandLine, edgeLink) is { Success: true } u)
        {
            var decoded = Uri.UnescapeDataString(u.Groups[1].Value);
            if (decoded.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || decoded.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return Quote(decoded);
        }
        if (WebLink().Match(commandLine) is { Success: true } w) return Quote(w.Groups[1].Value);
        if (LocalFile().Match(commandLine) is { Success: true } f && File.Exists(f.Groups[1].Value)) return Quote(f.Groups[1].Value);
        return null;
    }

    private static string Quote(string s) => "\"" + s.Replace("\"", "%22") + "\"";

    // ------------------------------------------------------------------------------------------------ report

    /// <summary>For "Check the PC": what Windows will open links and pages with for the kid, and what the catcher did.</summary>
    public object Report()
    {
        object? kid = null;
        try
        {
            var sid = ((SecurityIdentifier)new NTAccount(cfg.KidUser).Translate(typeof(SecurityIdentifier))).Value;
            using var hive = Registry.Users.OpenSubKey(sid);
            if (hive is null) kid = "not signed in (his settings are only readable while he is)";
            else
            {
                string? Choice(string path)
                {
                    using var k = hive.OpenSubKey(path + @"\UserChoice");
                    return k?.GetValue("ProgId") as string;
                }
                kid = new
                {
                    user_choice = Protocols.Select(p => (p, Choice($@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\{p}")))
                        .Concat(Extensions.Select(e => (e, Choice($@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{e}"))))
                        .ToDictionary(x => x.Item1, x => x.Item2 ?? "(none: Windows asks or uses his classes)"),
                    classes = Protocols.ToDictionary(p => p, p =>
                    {
                        using var k = hive.OpenSubKey($@"Software\Classes\{p}\shell\open\command");
                        return k?.GetValue("") as string;
                    }),
                };
            }
        }
        catch (Exception ex) { kid = $"could not read: {ex.Message}"; }

        string? ucpd = null;
        try
        {
            using var svc = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\UCPD");
            ucpd = svc is null ? "not on this PC" : $"start={svc.GetValue("Start")}";
        }
        catch { /* not readable */ }
        using var policy = Registry.LocalMachine.OpenSubKey(PolicyKey);
        lock (_gate)
        {
            return new
            {
                chrome_installed = File.Exists(ChromeExe),
                policy_file = policy?.GetValue("DefaultAssociationsConfiguration") as string,
                ucpd,
                edge_catcher = _watcher,
                kid,
                recent_edge_catches = _recent.ToList(),
            };
        }
    }
}
