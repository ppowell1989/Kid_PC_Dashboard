using System.Diagnostics;
using System.Text.RegularExpressions;
using KidsPc.Shared;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// Installs the Microsoft components Steam's games ask for (Visual C++), so Steam doesn't have to.
///
/// Steam downloads their installers next to the games ("Steamworks Shared\_CommonRedist"), runs them when a game that
/// needs one is started, and then writes down in the registry that it is done. For most of them it runs a small .cmd file.
/// On Adam's PC (2026-12-22) that .cmd ended in an error on every start, once in the same second in which the helper
/// closed a cmd.exe in his session. Steam then never writes it down and asks for an administrator again at the next
/// start, although the component is there. Here the same installers run ahead of time, as SYSTEM, and the same registry
/// value is written.
///
/// Microsoft's own games bring a tool that puts Xbox Gaming Services on the PC (GamingRepair.exe) in the same way:
/// Minecraft Dungeons II asked for an administrator at every start on Adam's PC (2026-12-23). That tool is never run
/// here: the helper has its own way to install Gaming Services, and with those in place the step is marked as done.
///
/// The kid can change every file in Steam's folder, so nothing in it is trusted: the installer is copied to a folder only
/// administrators can write in, has to be a Visual C++ setup with Microsoft's valid signature there, and the registry
/// values can only land in Steam's list of installed components.
/// </summary>
public sealed partial class SteamRuntimes(DeviceConfig cfg, ILogger<SteamRuntimes> log)
{
    private const int DotNet48 = 528040;    // the "Release" number of .NET Framework 4.8, part of Windows 11

    private const string SetupFolder = "KidsPc-setup-";
    private static readonly string ProgramFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

    private const string Repair = "GamingRepair";

    /// <summary>For Repair, Version is the game the step belongs to.</summary>
    private sealed record Wanted(string Folder, string Kind, string Version, string Name)
    {
        public string Key => Kind == Repair ? $@"SOFTWARE\{Version}\{Repair}" : $@"SOFTWARE\Valve\Steam\Apps\CommonRedist\{Kind}\{Version}";
        public string Id => $"{Kind} {Version} {Name}";
    }

    private readonly Dictionary<string, DateTimeOffset> _failed = [];
    private readonly Dictionary<string, string> _said = [];
    private DateTimeOffset _checkedAt;
    private Task _work = Task.CompletedTask;

    /// <summary>Called on every round of the helper's loop. Looks once a minute: a game's download brings its installers along.</summary>
    public void Tick()
    {
        if (!_work.IsCompleted || DateTimeOffset.Now - _checkedAt < TimeSpan.FromMinutes(1)) return;
        _checkedAt = DateTimeOffset.Now;
        _work = Task.Run(() =>
        {
            CleanUp();
            try { foreach (var w in Missing().Concat(MissingRepairs())) Handle(w); }
            catch (Exception ex) { log.LogWarning("could not look at Steam's game components: {Msg}", ex.Message); }
        });
    }

    // "x86 14.52.37025.0" { "HasRunKey" "HKEY_LOCAL_MACHINE\\Software\\Valve\\Steam\\Apps\\CommonRedist\\vcredist\\2022"
    [GeneratedRegex(@"""(?<name>[\w. ]{1,60})""\s*\{\s*""HasRunKey""\s*""HKEY_LOCAL_MACHINE\\+Software\\+Valve\\+Steam\\+Apps\\+CommonRedist\\+(?<kind>vcredist|\.NET)\\+(?<version>[\d.]{1,8})""", RegexOptions.IgnoreCase)]
    private static partial Regex Entry();

    // "GamingRuntime" { "HasRunKey" "HKEY_LOCAL_MACHINE\\Software\\Minecraft Dungeons II\\GamingRepair" ... "command 1" "...GamingRepair.exe..." }
    // The kid can write such a file himself. All it gets him is a "1" under a key that has to be called GamingRepair.
    [GeneratedRegex(@"""(?<name>[\w. ]{1,60})""\s*\{\s*""HasRunKey""\s*""HKEY_LOCAL_MACHINE\\+Software\\+(?<game>[^\\""{}\r\n]{1,80})\\+GamingRepair""[^{}]*\\GamingRepair\.exe", RegexOptions.IgnoreCase)]
    private static partial Regex RepairEntry();

    private static RegistryKey Machine() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);    // Steam is a 32-bit program

    private List<Wanted> Missing()
    {
        var root = Path.Combine(cfg.SteamPath, "steamapps", "common", "Steamworks Shared", "_CommonRedist");
        var list = new List<Wanted>();
        if (!Directory.Exists(root)) return list;
        using var hklm = Machine();
        foreach (var script in Directory.EnumerateFiles(root, "installscript.vdf", SearchOption.AllDirectories))
        {
            foreach (Match m in Entry().Matches(File.ReadAllText(script)))
            {
                var w = new Wanted(Path.GetDirectoryName(script)!, m.Groups["kind"].Value, m.Groups["version"].Value, m.Groups["name"].Value);
                using var key = hklm.OpenSubKey(w.Key);
                if (key?.GetValue(w.Name) is null && list.All(x => x.Id != w.Id)) list.Add(w);
            }
        }
        return list;
    }

    /// <summary>These steps are in each game's own folder, not in the shared one.</summary>
    private List<Wanted> MissingRepairs()
    {
        var games = Path.Combine(cfg.SteamPath, "steamapps", "common");
        var list = new List<Wanted>();
        if (!Directory.Exists(games)) return list;
        using var hklm = Machine();
        foreach (var game in Directory.EnumerateDirectories(games))
        {
            try
            {
                foreach (var script in Directory.EnumerateFiles(game, "*.vdf").Where(f => new FileInfo(f).Length < 1_000_000))
                    foreach (Match m in RepairEntry().Matches(File.ReadAllText(script)))
                    {
                        var w = new Wanted(game, Repair, m.Groups["game"].Value, m.Groups["name"].Value);
                        using var key = hklm.OpenSubKey(w.Key);
                        if (key?.GetValue(w.Name) is null && list.All(x => x.Id != w.Id)) list.Add(w);
                    }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Steam is still writing it: next look */ }
        }
        return list;
    }

    private void Handle(Wanted w)
    {
        if (_failed.TryGetValue(w.Id, out var at) && DateTimeOffset.Now - at < TimeSpan.FromHours(6)) return;
        try
        {
            string how;
            if (w.Kind == Repair)
            {
                if (Minecraft.GamingServicesReady()) how = "Gaming Services were already there";
                else if (PcHealth.GameRunning) return;
                else
                {
                    var why = GamingServicesSetup.InstallAsync(log).GetAwaiter().GetResult();   // on this class's own background task
                    if (why != "") throw new InvalidOperationException(why);
                    how = "Gaming Services installed";
                }
            }
            else if (w.Kind.Equals(".NET", StringComparison.OrdinalIgnoreCase))
            {
                if (DotNetRelease() < DotNet48) return;     // Windows 11 always has it; if not, Steam's own question stays
                how = "part of Windows";
            }
            else
            {
                var arch = w.Name.Split(' ')[0].ToLowerInvariant();
                if (arch is not ("x86" or "x64")) return;
                if (AlreadyThere(w, arch)) how = "already installed";
                else if (PcHealth.GameRunning) return;
                else { Install(w, arch); how = "installed"; }
            }
            using var hklm = Machine();
            using var key = hklm.CreateSubKey(w.Key);
            key.SetValue(w.Name, 1, RegistryValueKind.DWord);
            Say(w.Id, how);
            log.LogInformation("Steam component {Id}: {How}", w.Id, how);
        }
        catch (Exception ex)
        {
            _failed[w.Id] = DateTimeOffset.Now;
            Say(w.Id, "failed: " + ex.Message);
            log.LogWarning("Steam component {Id} could not be installed: {Msg}", w.Id, ex.Message);
        }
    }

    private static int DotNetRelease()
    {
        using var hklm = Machine();
        using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full");
        return key?.GetValue("Release") as int? ?? 0;
    }

    /// <summary>Visual C++ 2015 and later are one component that only gets newer: any version from the wanted one on will do.</summary>
    private static bool AlreadyThere(Wanted w, string arch)
    {
        if (!Version.TryParse(w.Name.Split(' ')[^1], out var want) || want.Major != 14) return false;
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var key = hklm.OpenSubKey($@"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\{arch}");
            if (key?.GetValue("Installed") is 1 && key.GetValue("Major") is int major && key.GetValue("Minor") is int minor && key.GetValue("Bld") is int build
                && new Version(major, minor, build) >= new Version(want.Major, want.Minor, Math.Max(0, want.Build))) return true;
        }
        return false;
    }

    private static void Install(Wanted w, string arch)
    {
        var source = new[] { $"VC_redist.{arch}.exe", $"vcredist_{arch}.exe" }.Select(f => Path.Combine(w.Folder, f)).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("its installer is not there");
        // Program Files: a kid's account can't write here, so what is checked is what runs.
        var dir = Path.Combine(ProgramFiles, SetupFolder + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var setup = Path.Combine(dir, $"vcredist_{arch}.exe");
            File.Copy(source, setup);
            var product = FileVersionInfo.GetVersionInfo(setup).ProductName ?? "";
            if (AdminRequests.Publisher(setup) != "Microsoft Corporation" || !product.StartsWith("Microsoft Visual C++", StringComparison.Ordinal))
                throw new InvalidOperationException("its installer is not Microsoft's");
            var (code, _) = PcHealth.Run(setup, "/q /norestart", (int)TimeSpan.FromMinutes(10).TotalMilliseconds);
            // 3010: done, complete after a restart. 1638: a newer one is already there.
            if (code is not (0 or 3010 or 1638)) throw new InvalidOperationException($"its installer ended with {code}");
        }
        finally { CleanUp(); }
    }

    /// <summary>Takes the copied installers off again. Windows can hold on to one for a moment after it ends, so whatever
    /// is still in use now goes on the next look, a minute later.</summary>
    private static void CleanUp()
    {
        foreach (var dir in Directory.EnumerateDirectories(ProgramFiles, SetupFolder + "*"))
            try { Directory.Delete(dir, true); } catch { /* still in use */ }
    }

    private void Say(string id, string what) { lock (_said) _said[id] = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm} {what}"; }

    /// <summary>For "Check the PC": what was done since the helper started.</summary>
    public object Report() { lock (_said) return new Dictionary<string, string>(_said); }
}
