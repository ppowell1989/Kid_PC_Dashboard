using System.Management;
using System.Net.Http.Json;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// A "Check the PC" report for the hub (command <c>diagnose</c>): who is signed in at the screen, whether the shell is
/// up, what each store looks like from the helper's side (Steam's own log lines and game manifests above all) and the
/// helper's recent log. It lets a parent, or whoever is fixing a stuck install, see what the PC sees without sitting at
/// it. Read-only: building it changes nothing on the PC. Holds no passwords or tokens.
/// </summary>
public sealed class Diagnostics(HttpClient http, DeviceConfig cfg, StateCache cache, GameDeployer deployer, PcHealth health, DriverUpdater drivers, DefaultApps defaults, AskForAdmin askForAdmin, GameFirewall gameFirewall, SteamRuntimes steamRuntimes, AdminRequests adminRequests, AddOns addons, ILogger<Diagnostics> log)
{
    public async Task<(bool Ok, string Result)> SendAsync(CancellationToken ct)
    {
        var report = Build();
        var r = await http.PostAsJsonAsync("/api/device/diagnostics", report, ct);
        log.LogInformation("check-up report sent: {Status}", (int)r.StatusCode);
        return r.IsSuccessStatusCode ? (true, "report sent") : (false, $"hub answered {(int)r.StatusCode}");
    }

    public Dictionary<string, object?> Build()
    {
        var report = new Dictionary<string, object?>
        {
            ["at"] = DateTimeOffset.Now,
            ["computer"] = Environment.MachineName,
            ["os"] = Environment.OSVersion.VersionString,
            ["arch"] = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(),
            ["helper_build"] = Updater.HelperVersion,
            ["shell_build"] = Updater.ShellVersion,
            ["kid_user"] = cfg.KidUser,
            ["console_session"] = Sessions.ConsoleSessionId,
            ["console_user"] = Sessions.ConsoleUser(),
            ["kid_here"] = Sessions.KidIsAtConsole(cfg.KidUser),
            ["rules_kid"] = cache.Rules?.Kid.Name,
        };
        Try(report, "windows_signin", () =>
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon");
            // No password values: only whether Windows signs someone in by itself, and who.
            return new { auto_admin_logon = k?.GetValue("AutoAdminLogon")?.ToString(), default_user = k?.GetValue("DefaultUserName")?.ToString(),
                password_stored_in_registry = k?.GetValue("DefaultPassword") is not null };
        });
        Try(report, "session_processes", SessionProcesses);
        Try(report, "installs", deployer.AttemptsReport);
        Try(report, "signed_in", () => deployer.SignedIn());
        Try(report, "free_gb", () => deployer.FreeGb());
        Try(report, "steam", deployer.SteamReport);
        Try(report, "run_as_kid", askForAdmin.Report);   // compatibility settings on Marvel Rivals' launcher; RunAsInvoker is right
        Try(report, "firewall", gameFirewall.Report);
        Try(report, "steam_components", steamRuntimes.Report);
        Try(report, "admin_boxes", adminRequests.Report);   // each time Windows asked for a parent's password on his screen
        Try(report, "minecraft", () => new
        {
            launcher = Minecraft.LauncherInstalled ? Minecraft.LauncherExe : "",
            gaming_services = Minecraft.GamingServicesExe(),
            bedrock_installed = Minecraft.BedrockInstalled(),
            winget = Minecraft.WingetExe(),
        });
        Try(report, "gaming_services", GamingServicesSetup.Report);
        Try(report, "default_apps", defaults.Report);
        Try(report, "wow_add_ons", addons.Report);
        Try(report, "minecraft_launcher", () =>
        {
            string sid = "";
            try { sid = ((System.Security.Principal.SecurityIdentifier)new System.Security.Principal.NTAccount(cfg.KidUser).Translate(typeof(System.Security.Principal.SecurityIdentifier))).Value; } catch { }
            return MinecraftLauncherSetup.Report(sid);
        });
        Try(report, "xbox_app", () =>
        {
            string sid = "";
            try { sid = ((System.Security.Principal.SecurityIdentifier)new System.Security.Principal.NTAccount(cfg.KidUser).Translate(typeof(System.Security.Principal.SecurityIdentifier))).Value; } catch { }
            return XboxAppSetup.Report(sid);
        });
        Try(report, "epic", () => { Epic.Profile = deployer.KidProfileDir(); return EpicSwitch.Report(cfg.KidUser); });
        // Crashes, heat and drivers: what Windows logged, what the graphics card reads now and over the last hour,
        // the readings saved to disk before the last start-up (so a crash's last minutes survive it), and drivers.
        Try(report, "clock", () => new
        {
            local = DateTimeOffset.Now.ToString("o"), utc = DateTimeOffset.UtcNow.ToString("o"), zone = TimeZoneInfo.Local.Id,
            booted = (DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64)).ToString("o"),
        });
        Try(report, "hardware", PcHealth.Hardware);
        Try(report, "gpu_now", () => PcHealth.GpuNow());
        Try(report, "cpu_now", () => PcHealth.CpuNow());
        Try(report, "power_plan", PcHealth.PowerPlan);
        Try(report, "memory_above_rating", PcHealth.MemoryAboveRating);
        Try(report, "crash_events", () => PcHealth.SystemEvents());
        Try(report, "app_crashes", () => PcHealth.AppEvents());
        Try(report, "crash_dumps", PcHealth.DumpFiles);
        Try(report, "drivers", PcHealth.KeyDrivers);
        Try(report, "devices_without_driver", PcHealth.ProblemDevices);
        Try(report, "driver_updates", () => drivers.Status);
        Try(report, "health_last_hour", () => health.RecentSamples(120).Where((_, i) => i % 2 == 0).ToList());   // every 30 s
        Try(report, "health_before_last_start", () =>
        {
            var booted = DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
            return PcHealth.DiskSamples(booted - TimeSpan.FromMinutes(30), booted, 120);
        });
        Try(report, "shell_log", () => ShellLogTail(deployer.KidProfileDir()));
        Try(report, "helper_log", () => RingLog.Instance.Lines());
        return report;
    }

    /// <summary>The end of the kid screen's own log (ShellLog in the shell): windows it hid or brought back, and crashes.</summary>
    private static string[] ShellLogTail(string profile)
    {
        var file = new FileInfo(Path.Combine(profile, "AppData", "Local", "KidsPc", "shell.log"));
        // The kid's own folder, read as SYSTEM: a link there must not turn this into a way to read other files.
        if (!file.Exists || file.LinkTarget is not null || file.Directory?.LinkTarget is not null) return [];
        using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > 40_000) fs.Seek(-40_000, SeekOrigin.End);
        using var sr = new StreamReader(fs);
        return sr.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(150).ToArray();
    }

    private static void Try(Dictionary<string, object?> report, string key, Func<object?> get)
    {
        try { report[key] = get(); }
        catch (Exception ex) { report[key] = $"(failed: {ex.GetType().Name}: {ex.Message})"; }
    }

    /// <summary>Program names running at the screen (the kid's session), with how many of each. No window titles.</summary>
    private static object SessionProcesses()
    {
        var session = Sessions.ConsoleSessionId;
        var counts = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var searcher = new ManagementObjectSearcher($"SELECT Name FROM Win32_Process WHERE SessionId = {session}");
        foreach (ManagementObject mo in searcher.Get())
        {
            var name = mo["Name"] as string ?? "?";
            counts[name] = counts.GetValueOrDefault(name) + 1;
        }
        return counts;
    }
}
