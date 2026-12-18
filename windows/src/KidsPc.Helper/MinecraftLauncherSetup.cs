using System.Text;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// Puts the Microsoft Store's Minecraft Launcher on the PC (Java Edition AND Minecraft for Windows in one app), as
/// SYSTEM, and retires Mojang's old launcher once the new one is set up for the kid. The old one (the installer package)
/// can only play Java: its Bedrock tab says "Incompatible with launcher" and it keeps asking to "Download the New
/// Launcher" (Barrett's PC, 2026-12-18). Patrick: "there should be a launcher that works for both."
///
/// The Store launcher is an Xbox games package, so it needs Xbox Gaming Services first (GamingServicesSetup). Then:
/// 1. the Store's own install service for every account on the PC (it's free, so no one's purchase is needed),
/// 2. winget's Store source.
/// When neither puts it on, the kid's screen shows its Store page instead (Launcher.cs), where one press of Install does.
/// </summary>
public static class MinecraftLauncherSetup
{
    public static string LastTranscript { get; private set; } = "";

    /// <summary>Returns "" when the Store launcher is on the PC afterwards, otherwise a short plain reason.</summary>
    public static async Task<string> InstallAsync(ILogger log, CancellationToken ct = default)
    {
        var t = new StringBuilder();
        void Note(string s) { t.AppendLine($"{DateTimeOffset.Now:HH:mm:ss} {s}"); log.LogInformation("minecraft launcher: {Msg}", s); }
        try
        {
            if (!Minecraft.GamingServicesReady())
            {
                Note("Xbox Gaming Services first");
                var gs = await GamingServicesSetup.InstallAsync(log, ct);
                Note(gs == "" ? "Gaming Services ready" : $"Gaming Services: {gs}");
                if (!Minecraft.GamingServicesReady())
                    return "Xbox Gaming Services, which the new Minecraft Launcher needs, isn't working on this PC yet.";
            }

            var (code, output) = await GamingServicesSetup.StoreInstallAsync(Minecraft.StoreLauncherProductId, ct);
            Note($"Store install service exited {code}: {GamingServicesSetup.Last(output, 800)}");
            if (await AppearedAsync(ct)) return "";
            var storeSaid = GamingServicesSetup.StoreResult(output);

            var winget = Minecraft.WingetExe();
            if (winget != "")
            {
                (code, output) = await GamingServicesSetup.RunAsync(winget,
                    $"install --id {Minecraft.StoreLauncherProductId} --source msstore --accept-package-agreements --accept-source-agreements --silent --disable-interactivity",
                    TimeSpan.FromMinutes(20), ct);
                Note($"winget install exited {GamingServicesSetup.Hex(code)}: {GamingServicesSetup.Last(output)}");
                if (await AppearedAsync(ct)) return "";
            }
            return $"The Microsoft Store didn't put the new Minecraft Launcher on by itself ({(storeSaid == "" ? "no answer" : storeSaid)}). "
                + "Its Store page opens on the kid's screen instead: pressing Install there once puts it on.";
        }
        catch (Exception ex)
        {
            Note($"failed: {ex.Message}");
            return ex.Message;
        }
        finally
        {
            LastTranscript = t.ToString();
        }
    }

    private static async Task<bool> AppearedAsync(CancellationToken ct)
    {
        for (var i = 0; i < 20; i++)
        {
            if (Minecraft.StoreLauncherOnPc()) return true;
            await Task.Delay(3000, ct);
        }
        return false;
    }

    /// <summary>Once the Store launcher is set up for the kid, takes the old launcher (the installer package) off, so
    /// nothing opens it again. His worlds and Java versions live in his .minecraft folder and stay. Returns what it did.</summary>
    public static string RetireOldLauncher(string kidSid, ILogger log)
    {
        if (!Minecraft.OldLauncherInstalled || Minecraft.StoreLauncherAppIdFor(kidSid) is null) return "";
        try
        {
            foreach (var root in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
            {
                using var uninstall = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(root);
                if (uninstall is null) continue;
                foreach (var code in uninstall.GetSubKeyNames())
                {
                    using var k = uninstall.OpenSubKey(code);
                    if (!string.Equals(k?.GetValue("DisplayName") as string, "Minecraft Launcher", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!code.StartsWith('{')) continue;   // only the installer package; the Store app isn't listed here this way
                    foreach (var p in System.Diagnostics.Process.GetProcessesByName("MinecraftLauncher"))
                    {
                        try { if (Minecraft.IsLauncherPath(p.MainModule?.FileName ?? "")) p.Kill(true); }
                        catch { /* gone, or not ours to see */ }
                        finally { p.Dispose(); }
                    }
                    var (exit, _) = PcHealth.Run("msiexec.exe", $"/x {code} /qn /norestart", 300_000);
                    log.LogInformation("old Minecraft Launcher removed (msiexec exit {Code})", exit);
                    return $"old launcher removed (msiexec {exit})";
                }
            }
        }
        catch (Exception ex) { log.LogWarning("could not remove the old Minecraft Launcher: {Msg}", ex.Message); return $"old launcher not removed: {ex.Message}"; }
        return "";
    }

    public static object Report(string kidSid) => new
    {
        on_pc = Minecraft.StoreLauncherOnPc(),
        app_id_for_kid = kidSid == "" ? null : Minecraft.StoreLauncherAppIdFor(kidSid),
        xbox_games_folder = Directory.Exists(Minecraft.StoreLauncherFolder)
            ? Directory.EnumerateFileSystemEntries(Minecraft.StoreLauncherFolder, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true })
                .Where(f => !f.EndsWith(".pak", StringComparison.OrdinalIgnoreCase)).Take(30).ToArray()
            : [],
        package_folders = SafeDirs(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps"), Minecraft.StoreLauncherPackageName + "_*"),
        old_launcher = Minecraft.OldLauncherInstalled ? Minecraft.LauncherExe : "",
        windows_says = PcHealth.Run("powershell.exe", "-NoProfile -NonInteractive -Command \"Get-AppxPackage -AllUsers | Where-Object { $_.Name -like '*4297127D64EC6*' -or $_.InstallLocation -like '*Minecraft*' } | ForEach-Object { $_.PackageFullName + ' at ' + $_.InstallLocation + ' users=' + (($_.PackageUserInformation | ForEach-Object { $_.UserSecurityId.Username + ':' + $_.InstallState }) -join ',') }\"", 60_000)
            .Output.Split('\n').Select(l => l.Trim()).Where(l => l != "").ToArray(),
        last_install = LastTranscript.Split('\n').Select(l => l.TrimEnd()).Where(l => l != "").ToArray(),
    };

    private static string[] SafeDirs(string dir, string pattern)
    {
        try { return Directory.EnumerateDirectories(dir, pattern).ToArray(); } catch { return []; }
    }
}
