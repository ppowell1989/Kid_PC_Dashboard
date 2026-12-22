using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using KidsPc.Shared;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// The allow-list of programs for the kid's account, in two layers:
///
/// 1. Windows' own software restriction rules (machine policy, HKLM\SOFTWARE\Policies\Microsoft\Windows\Safer).
///    A program may start only from a folder an administrator installed it to: Windows, Program Files, the store
///    and game folders this PC uses, and whatever a parent allowed. Anything else (a download, a copy on a USB stick,
///    a program dropped in his own folders, a "non-Steam game" added in Steam) is refused by Windows before it runs.
///    The rules leave administrators alone (PolicyScope 1), so this service, installers and a parent's
///    "Run as administrator" are never stopped. They work on every Windows 11 edition, Home included.
/// 2. This helper closes any program in his session that sits outside those folders anyway (if Windows' rules are
///    not in force yet, or are switched off), and tells the hub about every program Windows refused, so a parent
///    sees it and can allow it with one tap.
///
/// A parent switches it off per kid on the dashboard; that takes the rules off the PC again.
/// </summary>
public sealed class AppControl(DeviceConfig cfg, GameLibrary library, EventQueue events, ILogger<AppControl> log)
{
    private const string SaferKey = @"SOFTWARE\Policies\Microsoft\Windows\Safer\CodeIdentifiers";
    private const string Disallowed = "0", Unrestricted = "262144";
    private const string Marker = "KidsPc";     // our rules, not someone else's: only ours are ever taken off

    // File types Windows checks when something is opened by double-click or ShellExecute. Programs (.exe) are always
    // checked. Shortcuts (.lnk) are left out on purpose: shortcuts live in user folders and only point at programs.
    private static readonly string[] ExecutableTypes =
        ["ADE", "ADP", "BAS", "BAT", "CHM", "CMD", "COM", "CPL", "CRT", "EXE", "HLP", "HTA", "INF", "INS", "ISP", "JS", "JSE",
         "MDB", "MDE", "MSC", "MSI", "MSP", "MST", "OCX", "PCD", "PIF", "PS1", "REG", "SCR", "SHS", "VB", "VBE", "VBS", "WSC", "WSF", "WSH"];

    private static readonly string Win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string ProgramData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    private static readonly string SystemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

    /// <summary>Folders inside Windows that a standard account can write to. A program saved there would otherwise
    /// pass as part of Windows. (The usual list from Microsoft's own App Control guidance.)</summary>
    private static readonly string[] WritableInsideWindows =
    [
        @"Temp", @"Tasks", @"tracing", @"Registration\CRMLog", @"debug\WIA", @"PLA",
        @"System32\Tasks", @"System32\Tasks_Migrated", @"System32\FxsTmp", @"System32\com\dmp", @"System32\LogFiles\WMI",
        @"System32\Microsoft\Crypto\RSA\MachineKeys", @"System32\spool\PRINTERS", @"System32\spool\SERVERS",
        @"System32\spool\drivers\color", @"SysWOW64\Tasks", @"SysWOW64\FxsTmp", @"SysWOW64\com\dmp",
    ];

    private volatile Plan _plan = new(false, [], [], []);
    private string _written = "";
    private DateTimeOffset _checkedAt;
    private long _lastRecord = -1;
    private readonly Dictionary<string, DateTimeOffset> _told = new(StringComparer.OrdinalIgnoreCase);   // one report per program per 10 minutes

    /// <summary>On: the rules are in force. Roots: folders programs may start from. Files: single programs a parent
    /// allowed. Denied: folders under a root that he can write to, so they don't count.</summary>
    private sealed record Plan(bool On, string[] Roots, string[] Files, string[] Denied);

    public bool On => _plan.On;

    /// <summary>Brings the PC's rules in line with the hub's. Cheap when nothing changed; looks at the registry again
    /// every few minutes so rules removed on the PC are put back.</summary>
    public void Apply(Rules rules)
    {
        var plan = MakePlan(rules);
        _plan = plan;
        var fingerprint = Fingerprint(plan);
        if (fingerprint == _written && DateTimeOffset.Now - _checkedAt < TimeSpan.FromMinutes(5)) return;
        try
        {
            var changed = plan.On ? Write(plan) : Remove();
            if (changed)
            {
                log.LogInformation("app allow-list {State}: {Roots} folders, {Files} programs", plan.On ? "on" : "off", plan.Roots.Length, plan.Files.Length);
                events.Add("app_control", plan.On ? "on" : "off");
                RefreshPolicy();
            }
            _written = fingerprint;
            _checkedAt = DateTimeOffset.Now;
        }
        catch (Exception ex) { log.LogWarning("could not set the app allow-list: {Msg}", ex.Message); }
    }

    /// <summary>Whether a program may run in his account: always while the allow-list is off.</summary>
    public bool Allowed(string path)
    {
        var plan = _plan;
        if (!plan.On) return true;
        return IsAllowed(plan, path);
    }

    private static bool IsAllowed(Plan plan, string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch { return false; }
        if (plan.Files.Any(f => f.Equals(full, StringComparison.OrdinalIgnoreCase))) return true;
        if (plan.Denied.Any(d => Under(full, d))) return false;
        return plan.Roots.Any(r => Under(full, r));
    }

    private static bool Under(string path, string folder) =>
        path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private Plan MakePlan(Rules rules)
    {
        var lockdown = rules.Lockdown ?? new Lockdown();
        if (!lockdown.AppControl) return new(false, [], [], []);
        var managed = rules.ManagedApps ?? ["steam", "chrome"];
        var roots = new List<string>
        {
            Win,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")),        // this program and the kid screen
            Path.Combine(SystemDrive, "XboxGames"),                                 // Game Pass and Minecraft for Windows
            Path.Combine(ProgramData, @"Microsoft\Windows Defender"),               // Windows' own virus scanner
            Path.Combine(ProgramData, @"Microsoft\Windows Defender Advanced Threat Protection"),
            cfg.SteamPath, cfg.EpicGamesRoot, cfg.BattleNetGamesRoot,
        };
        if (Environment.GetEnvironmentVariable("ProgramFiles(Arm)") is { Length: > 0 } arm) roots.Add(arm);
        try { roots.AddRange(library.SteamLibraryFolders()); } catch { /* the main Steam folder is there already */ }
        if (Path.GetDirectoryName(cfg.BattleNetPath) is { Length: > 0 } bn) roots.Add(bn);
        if (managed.Contains("battlenet"))
        {
            // Battle.net runs its updater (Agent) and installers from here, as the kid.
            roots.Add(Path.Combine(ProgramData, "Battle.net"));
            roots.Add(Path.Combine(ProgramData, "Blizzard Entertainment"));
        }
        if (managed.Contains("epic") || Epic.LauncherInstalled)
        {
            roots.Add(Path.Combine(ProgramData, "Epic"));   // the Epic app's own updates
            // Epic's new launcher (the PCs' launcher from 2026-12-18) lives in the kid's own folder and updates itself
            // there, and its setup runs as the kid from the helper's downloads. Games go wherever its records say.
            Epic.Profile = library.KidProfile();
            roots.Add(Epic.NewFolder);
            foreach (var r in Epic.V2Records())
                if (r.Dir.Length > 3 && Path.IsPathFullyQualified(r.Dir)) roots.Add(r.Dir);
        }
        if (managed.Contains("minecraft"))
        {
            // The Minecraft Launcher downloads its own Java into his profile, and runs the game with it.
            var profile = library.KidProfile();
            roots.Add(Path.Combine(Minecraft.GameDir(profile), "runtime"));
            roots.Add(Path.Combine(profile, @"AppData\Local\Packages\Microsoft.4297127D64EC6_8wekyb3d8bbwe\LocalCache\Local\runtime"));
        }
        // CurseForge installs into his own folder. Always on the list, because a running program keeps the rules it
        // started with; the helper closes anything from that folder unless a parent has CurseForge open (AddOns).
        CurseForge.Profile = library.KidProfile();
        roots.Add(CurseForge.Folder);
        // A game a parent added as a program on this PC ("direct") runs from its own folder.
        foreach (var g in rules.Games.Where(g => g.Launcher == "direct" && Path.IsPathFullyQualified(g.LaunchRef)))
            if (Path.GetDirectoryName(g.LaunchRef) is { Length: > 3 } dir) roots.Add(dir);

        var files = new List<string> { Path.Combine(DeviceConfig.Dir, "downloads", "EpicGamesLauncherSetup-x86_64.exe"), CurseForgeSetup.SetupFile };
        foreach (var a in lockdown.Allowed ?? [])
        {
            if (string.IsNullOrWhiteSpace(a) || !Path.IsPathFullyQualified(a) || a.Length < 4) continue;   // never a whole drive
            var p = Path.GetFullPath(a.Trim());
            if (p.EndsWith('\\') || Directory.Exists(p)) roots.Add(p);
            else files.Add(p);
        }
        // The WoW add-on folders are his to write to (AddOns), so no program may start from them.
        var denied = WritableInsideWindows.Select(w => Path.Combine(Win, w))
            .Concat(library.AllWarcraftFolders().Select(g => Path.Combine(g, "Interface", "AddOns"))).ToArray();
        return new(true,
            roots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => Path.GetFullPath(r).TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray(),
            files.Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray(), denied);
    }

    private static string Fingerprint(Plan p) =>
        p.On ? string.Join("|", p.Roots) + "#" + string.Join("|", p.Files) : "off";

    // ------------------------------------------------------------------ Windows' software restriction rules

    /// <summary>A rule's name is made from what it covers, so writing the same rules again changes nothing.</summary>
    private static string RuleId(string level, string path)
    {
        var h = MD5.HashData(Encoding.UTF8.GetBytes($"{level}|{path.ToLowerInvariant()}"));
        return new Guid(h).ToString("B");
    }

    /// <summary>Writes the rules. New allow rules go in before the default turns to "refuse", and stale ones come out
    /// last, so there is never a moment when everything is refused. True when anything changed.</summary>
    private static bool Write(Plan plan)
    {
        using var root = Registry.LocalMachine.CreateSubKey(SaferKey, writable: true);
        var changed = false;
        var want = new Dictionary<string, (string Level, string Path)>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in plan.Roots.Concat(plan.Files)) want[RuleId(Unrestricted, r)] = (Unrestricted, r);
        foreach (var d in plan.Denied) want[RuleId(Disallowed, d)] = (Disallowed, d);

        foreach (var (id, (level, path)) in want)
        {
            using var k = root.CreateSubKey($@"{level}\Paths\{id}", writable: true);
            if (k.GetValue("ItemData") as string == path) continue;
            k.SetValue("ItemData", path, RegistryValueKind.String);
            k.SetValue("SaferFlags", 0, RegistryValueKind.DWord);
            k.SetValue("Description", "Kids PC", RegistryValueKind.String);
            k.SetValue("LastModified", DateTime.UtcNow.ToFileTimeUtc(), RegistryValueKind.QWord);
            changed = true;
        }

        changed |= Set(root, "TransparentEnabled", 1);      // programs only, not every DLL they load
        changed |= Set(root, "PolicyScope", 1);             // everyone except administrators
        changed |= Set(root, "AuthenticodeEnabled", 0);
        if (root.GetValue("ExecutableTypes") is not string[] types || !types.SequenceEqual(ExecutableTypes))
        {
            root.SetValue("ExecutableTypes", ExecutableTypes, RegistryValueKind.MultiString);
            changed = true;
        }
        // Last of all: until the scope above says "not administrators", a refusal would hit them too (it stopped a
        // new PC's setup half way, 2026-12-22).
        changed |= Set(root, "DefaultLevel", 0);            // anything not covered by a rule: refused
        changed |= Set(root, Marker, 1);

        foreach (var level in new[] { Disallowed, Unrestricted })
        {
            using var paths = root.OpenSubKey($@"{level}\Paths", writable: true);
            if (paths is null) continue;
            foreach (var id in paths.GetSubKeyNames().Where(n => !want.ContainsKey(n)))
            {
                paths.DeleteSubKeyTree(id, throwOnMissingSubKey: false);
                changed = true;
            }
        }
        return changed;
    }

    private static bool Set(RegistryKey k, string name, int value)
    {
        if (k.GetValue(name) is int now && now == value) return false;
        k.SetValue(name, value, RegistryValueKind.DWord);
        return true;
    }

    /// <summary>Takes our rules off. Rules this program didn't write are left alone. True when anything changed.</summary>
    private static bool Remove()
    {
        using var root = Registry.LocalMachine.OpenSubKey(SaferKey, writable: false);
        if (root?.GetValue(Marker) is not int) return false;
        Registry.LocalMachine.DeleteSubKeyTree(SaferKey, throwOnMissingSubKey: false);
        return true;
    }

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RefreshPolicyEx([MarshalAs(UnmanagedType.Bool)] bool machine, uint options);

    /// <summary>Tells Windows the machine policy changed. Programs started from now on see the new rules; a sign-in
    /// started before them may need the next sign-in for every part to follow.</summary>
    private static void RefreshPolicy()
    {
        // Off the hub loop: a forced policy refresh can take a while, and commands from the hub wait behind it.
        _ = Task.Run(() => { try { RefreshPolicyEx(true, 1 /* RP_FORCE */); } catch { /* the next sign-in reads them anyway */ } });
    }

    // ------------------------------------------------------------------ programs Windows refused

    /// <summary>Programs Windows refused to start since the last look (the Application log's software restriction
    /// events 865 to 868), reported to the hub while the kid is signed in. The first look only finds the place.</summary>
    public void ReportRefused(bool kidHere)
    {
        if (!_plan.On && _lastRecord >= 0) return;
        try
        {
            var query = new EventLogQuery("Application", PathType.LogName,
                "*[System[(EventID=865 or EventID=866 or EventID=867 or EventID=868)]]") { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            var newest = _lastRecord;
            var found = new List<string>();
            for (var n = 0; n < 200; n++)
            {
                using var e = reader.ReadEvent();
                if (e is null) break;
                var id = e.RecordId ?? 0;
                if (id <= _lastRecord) break;
                newest = Math.Max(newest, id);
                if (_lastRecord < 0 || !kidHere) continue;
                if (e.ProviderName?.Contains("SoftwareRestriction", StringComparison.OrdinalIgnoreCase) != true) continue;
                if (e.Properties.Count > 0 && e.Properties[0].Value is string path && path.Length > 3
                    && !CurseForge.Owns(path))   // CurseForge trying to update itself: the helper does that
                    found.Add(path);
            }
            _lastRecord = Math.Max(newest, 0);
            foreach (var path in found.Distinct(StringComparer.OrdinalIgnoreCase)) Tell(path, "refused by Windows");
        }
        catch (Exception ex) { log.LogDebug("could not read refused programs: {Msg}", ex.Message); }
    }

    /// <summary>One line on the dashboard per program per 10 minutes. Detail is the full path, which is what a parent's
    /// "Allow" sends back.</summary>
    public void Tell(string path, string how)
    {
        lock (_told)
        {
            if (_told.TryGetValue(path, out var at) && DateTimeOffset.Now - at < TimeSpan.FromMinutes(10)) return;
            _told[path] = DateTimeOffset.Now;
        }
        log.LogInformation("program not on the allow-list ({How}): {Path}", how, path);
        events.Add("app_blocked", path);
    }
}
