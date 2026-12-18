using System.Diagnostics;
using System.Management;
using System.Security.Principal;
using KidsPc.Shared;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// Epic's new launcher (a Preview, late 2026) installs into the kid's own account folder
/// (%LOCALAPPDATA%\Epic Games\Launcher) and claims the com.epicgames.launcher:// links for that account. It is meant to
/// replace the regular launcher, but it can't remove that one from a standard account (it is installed for the whole PC),
/// and the helper would put it back anyway. With both on the PC the regular launcher only shows "New Epic Games Launcher
/// Detected" (Adam's PC, 2026-12-18). Installs, sign-in checks and lockdown are built on the regular launcher, so the
/// helper takes the Preview off the kid's account whenever it turns up (for example after "Switch to the New Launcher"):
/// closes it, gives the links back to the regular launcher, drops its Apps entry and deletes its program folder.
/// Its records (%LOCALAPPDATA%\com.epicgames.eglv2) and any game it installed are left alone.
/// </summary>
public static class EpicPreview
{
    /// <summary>Uninstall key the Preview writes for the account (from winget-pkgs issue 470786).</summary>
    private const string UninstallGuid = "{D0769F44-D459-450F-B084-CAE38062C75B}";

    public static string Folder(string profile) => Path.Combine(profile, "AppData", "Local", "Epic Games", "Launcher");

    public static string Exe(string profile) => Path.Combine(Folder(profile), "EpicGamesLauncher.exe");

    public static bool IsPreviewPath(string profile, string path) =>
        path.StartsWith(Folder(profile) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns true when something was removed. Does nothing unless the regular launcher is on the PC.</summary>
    public static bool RemoveIfPresent(string kidUser, string profile, EventQueue events, ILogger log)
    {
        if (!Epic.LauncherInstalled || string.IsNullOrEmpty(kidUser)) return false;
        var folder = Folder(profile);
        var sid = Sid(kidUser);
        var hasFolder = File.Exists(Exe(profile));
        var linkTaken = sid is not null && LinkPointsInto(sid, folder);
        if (!hasFolder && !linkTaken) return false;

        var closed = 0;
        foreach (var (pid, path) in Processes("EpicGamesLauncher.exe", "EpicWebHelper.exe"))
        {
            if (!path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            try { using var p = Process.GetProcessById(pid); p.Kill(entireProcessTree: true); p.WaitForExit(5000); closed++; }
            catch { /* already gone */ }
        }
        if (sid is not null)
        {
            try
            {
                using var users = Registry.Users.OpenSubKey(sid, writable: true);   // loaded while he is signed in
                if (users is not null)
                {
                    if (LinkPointsInto(sid, folder)) users.DeleteSubKeyTree(@"Software\Classes\com.epicgames.launcher", false);
                    using var un = users.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall", writable: true);
                    if (un is not null)
                        foreach (var name in un.GetSubKeyNames())
                        {
                            using var k = un.OpenSubKey(name);
                            var at = k?.GetValue("InstallLocation") as string ?? "";
                            if (name.Equals(UninstallGuid, StringComparison.OrdinalIgnoreCase)
                                || at.TrimEnd('\\').Equals(folder, StringComparison.OrdinalIgnoreCase))
                            {
                                k?.Dispose();
                                un.DeleteSubKeyTree(name, false);
                            }
                        }
                }
            }
            catch (Exception ex) { log.LogWarning("Epic Preview: couldn't tidy the registry: {Msg}", ex.Message); }
        }
        var deleted = false;
        for (var i = 0; i < 3 && Directory.Exists(folder); i++)
        {
            try { Directory.Delete(folder, recursive: true); deleted = true; }
            catch (Exception ex) when (i < 2) { log.LogDebug("Epic Preview folder busy: {Msg}", ex.Message); Thread.Sleep(2000); }
            catch (Exception ex) { log.LogWarning("Epic Preview: couldn't delete {Folder}: {Msg}", folder, ex.Message); }
        }
        log.LogInformation("removed Epic's Preview launcher from {Kid}'s account (closed {N}, folder deleted {Deleted})", kidUser, closed, deleted);
        events.Add("epic_preview_removed", "Epic's new Preview launcher was taken off; the regular Epic Games launcher stays");
        return true;
    }

    /// <summary>For "Check the PC": both launchers, which one the links open, and what the Preview has recorded.</summary>
    public static object Report(string kidUser, string profile)
    {
        var sid = Sid(kidUser);
        string link = "";
        try
        {
            using var k = sid is null ? null : Registry.Users.OpenSubKey($@"{sid}\Software\Classes\com.epicgames.launcher\shell\open\command");
            link = k?.GetValue("") as string ?? "";
        }
        catch { }
        var records = Path.Combine(profile, "AppData", "Local", "com.epicgames.eglv2", "installations.jsonl");
        return new
        {
            regular = Epic.LauncherInstalled ? Epic.LauncherExe : "",
            preview = File.Exists(Exe(profile)) ? Exe(profile) : "",
            kid_link_opens = link,
            running = Processes("EpicGamesLauncher.exe").Select(p => p.Path).ToArray(),
            preview_installs = File.Exists(records) ? File.ReadLines(records).Take(20).Select(l => l.Length > 400 ? l[..400] : l).ToArray() : [],
        };
    }

    private static bool LinkPointsInto(string sid, string folder)
    {
        try
        {
            using var k = Registry.Users.OpenSubKey($@"{sid}\Software\Classes\com.epicgames.launcher\shell\open\command");
            return (k?.GetValue("") as string ?? "").Contains(folder, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string? Sid(string user)
    {
        try { return ((SecurityIdentifier)new NTAccount(user).Translate(typeof(SecurityIdentifier))).Value; }
        catch { return null; }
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
