using System.Diagnostics;
using System.Management;
using KidsPc.Shared;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// The kids' PCs use Epic's NEW launcher (Patrick, 2026-12-18: he installed it by hand on Barrett's PC). It installs per
/// account, into the kid's own %LOCALAPPDATA%\Epic Games\Launcher, and is meant to replace the regular launcher, which it
/// can't remove from a standard account because that one is installed for the whole PC. With both there, the regular one
/// only shows "New Epic Games Launcher Detected". So the helper:
/// - puts the new launcher on for the kid when it is missing: downloads Epic's setup and starts it as the kid, on his
///   screen (it installs per account, so it has to run as him; no silent switch is known, so someone may need to press
///   its button once);
/// - once the new one is there, uninstalls the regular launcher for the whole PC (as SYSTEM, which the kid can't).
///   Games stay: the new launcher picks up the old one's installs on its first start.
/// </summary>
public static class EpicSwitch
{
    private static readonly string Downloads = Path.Combine(DeviceConfig.Dir, "downloads");
    private static DateTimeOffset _legacyTried = DateTimeOffset.MinValue;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(20) };

    /// <summary>The AppInstaller step for "epic". "" once the new launcher is on the PC, else a short plain reason.</summary>
    public static async Task<string> InstallNewAsync(DeviceConfig cfg, ILogger log)
    {
        if (Epic.NewInstalled) return "";
        if (!Sessions.KidIsAtConsole(cfg.KidUser))
            return "Epic's launcher installs for the kid's own account, so it goes on once he is signed in to the PC.";
        Directory.CreateDirectory(Downloads);
        var setup = Path.Combine(Downloads, "EpicGamesLauncherSetup-x86_64.exe");
        await using (var src = await Http.GetStreamAsync(Epic.NewSetupUrl))
        await using (var dst = File.Create(setup))
            await src.CopyToAsync(dst);
        var sig = PcHealth.Run("powershell.exe", $"-NoProfile -NonInteractive -Command \"(Get-AuthenticodeSignature '{setup}').SignerCertificate.Subject\"", 60_000).Output;
        if (!sig.Contains("Epic Games", StringComparison.OrdinalIgnoreCase))
        {
            log.LogWarning("Epic setup signature not Epic's: {Sig}", sig.Trim());
            File.Delete(setup);
            return "The Epic Games download wasn't signed by Epic, so it wasn't run.";
        }
        var pid = KidLockdown.StartAs(Sessions.ConsoleSessionId, setup, "");
        log.LogInformation("started Epic's launcher setup as {Kid} (pid {Pid})", cfg.KidUser, pid);
        for (var i = 0; i < 120 && !Epic.NewInstalled; i++) await Task.Delay(5000);   // up to 10 minutes
        if (Epic.NewInstalled) return "";
        return "Epic's setup is open on the kid's screen. Press its Install button once to finish.";
    }

    /// <summary>With the new launcher there, take the regular one off the PC. Once every 30 minutes at most.</summary>
    public static void RemoveLegacyIfNewPresent(EventQueue events, ILogger log)
    {
        if (!Epic.NewInstalled || !Epic.LegacyInstalled) return;
        if (DateTimeOffset.Now - _legacyTried < TimeSpan.FromMinutes(30)) return;
        _legacyTried = DateTimeOffset.Now;
        try
        {
            foreach (var (pid, path) in Processes("EpicGamesLauncher.exe", "EpicWebHelper.exe"))
                if (Epic.LauncherFolders.Any(f => path.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    try { using var p = Process.GetProcessById(pid); p.Kill(entireProcessTree: true); } catch { }
            var codes = LegacyProductCodes();
            foreach (var code in codes)
            {
                using var p = Process.Start(new ProcessStartInfo("msiexec.exe", $"/x {code} /qn /norestart") { UseShellExecute = false, CreateNoWindow = true })!;
                p.WaitForExit(10 * 60_000);
                log.LogInformation("uninstalled the regular Epic launcher {Code}: exit {Exit}", code, p.ExitCode);
            }
            if (codes.Count == 0) log.LogWarning("regular Epic launcher is on the PC but has no Windows Installer entry");
            if (!Epic.LegacyInstalled) events.Add("epic_old_removed", "The old Epic Games launcher was taken off; the new one stays");
        }
        catch (Exception ex) { log.LogWarning("could not remove the regular Epic launcher: {Msg}", ex.Message); }
    }

    /// <summary>For "Check the PC": both launchers, what Epic's links open for the kid, what runs, the new one's records.</summary>
    public static object Report(string kidUser)
    {
        string link = "";
        try
        {
            var sid = ((System.Security.Principal.SecurityIdentifier)new System.Security.Principal.NTAccount(kidUser)
                .Translate(typeof(System.Security.Principal.SecurityIdentifier))).Value;
            using var k = Registry.Users.OpenSubKey($@"{sid}\Software\Classes\com.epicgames.launcher\shell\open\command");
            link = k?.GetValue("") as string ?? "";
        }
        catch { }
        return new
        {
            regular = Epic.LegacyInstalled ? Epic.LegacyExe : "",
            regular_msi = LegacyProductCodes(),
            @new = Epic.NewInstalled ? Epic.NewExe : "",
            new_signed_in = Epic.V2SignedIn(),
            kid_link_opens = link,
            running = Processes("EpicGamesLauncher.exe").Select(p => p.Path).ToArray(),
            new_installs = Epic.V2Records().Select(r => new { r.AppName, r.Namespace, r.ItemId, r.Dir, r.Complete, r.LaunchExe }).ToArray(),
            new_data_files = Directory.Exists(Epic.V2Data)
                ? Directory.EnumerateFileSystemEntries(Epic.V2Data).Select(Path.GetFileName).Take(40).ToArray() : [],
        };
    }

    private static List<string> LegacyProductCodes()
    {
        var codes = new List<string>();
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var un = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (un is null) continue;
            foreach (var name in un.GetSubKeyNames())
            {
                using var k = un.OpenSubKey(name);
                if (k?.GetValue("DisplayName") as string != "Epic Games Launcher") continue;
                if (!name.StartsWith('{') || k.GetValue("WindowsInstaller") is not int wi || wi != 1) continue;
                if (!codes.Contains(name, StringComparer.OrdinalIgnoreCase)) codes.Add(name);
            }
        }
        return codes;
    }

    private static List<(int Pid, string Path)> Processes(params string[] names)
    {
        var list = new List<(int, string)>();
        try
        {
            var where = string.Join(" OR ", names.Select(n => $"Name = '{n}'"));
            using var s = new ManagementObjectSearcher($"SELECT ProcessId, ExecutablePath FROM Win32_Process WHERE {where}");
            foreach (ManagementObject mo in s.Get())
                if (mo["ExecutablePath"] is string p) list.Add((Convert.ToInt32(mo["ProcessId"]), p));
        }
        catch { }
        return list;
    }
}
