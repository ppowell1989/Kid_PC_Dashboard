using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.RegularExpressions;
using KidsPc.Shared;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// Puts the newest CurseForge app on the PC, or brings the one there up to date, without anyone pressing anything.
/// Its setup installs for one account, so it runs as the kid, silently. The app can't update itself here: its updater
/// starts programs from his own folders, which the allow-list refuses. So an old version is taken off first (the
/// account's settings in AppData\Roaming stay) and the new one goes on fresh.
/// </summary>
public static partial class CurseForgeSetup
{
    public static readonly string SetupFile = Path.Combine(DeviceConfig.Dir, "downloads", "curseforge-setup.exe");
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ca0e291c-abd4-5fc3-b6a0-3d4333eccbd7";

    private static readonly SemaphoreSlim One = new(1, 1);
    // Their download site compresses files whether asked to or not, so they must be unpacked on arrival.
    private static readonly HttpClient Http = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromMinutes(20) };

    [GeneratedRegex(@"^version:\s*(\S+)\s*$", RegexOptions.Multiline)] private static partial Regex VersionLine();
    [GeneratedRegex(@"^\s*(?:-\s*)?url:\s*(https://[a-z0-9.-]+\.overwolf\.com/\S+\.exe)\s*$", RegexOptions.Multiline)] private static partial Regex UrlLine();
    [GeneratedRegex(@"^\s*sha512:\s*([A-Za-z0-9+/=]{88})\s*$", RegexOptions.Multiline)] private static partial Regex HashLine();

    /// <summary>"" once an up-to-date CurseForge is there, else a short plain reason.</summary>
    public static async Task<string> BringUpToDateAsync(DeviceConfig cfg, ILogger log)
    {
        await One.WaitAsync();
        try
        {
            var latest = await Http.GetStringAsync(CurseForge.LatestUrl);
            var (version, url, hash) = (VersionLine().Match(latest).Groups[1].Value, UrlLine().Match(latest).Groups[1].Value, HashLine().Match(latest).Groups[1].Value);
            if (version == "" || url == "" || hash == "") return "CurseForge's download page has changed, so the newest version couldn't be found.";
            if (CurseForge.Installed && FileVersionInfo.GetVersionInfo(CurseForge.Exe).ProductVersion?.Trim().Replace('-', '.') == version.Replace('-', '.')) return "";   // 1.342.0-45837 is 1.342.0.45837 in the program
            if (!Sessions.KidIsAtConsole(cfg.KidUser)) return "CurseForge installs for the kid's own account, so he has to be signed in to the PC.";

            Directory.CreateDirectory(Path.GetDirectoryName(SetupFile)!);
            await using (var src = await Http.GetStreamAsync(url))
            await using (var dst = File.Create(SetupFile))
                await src.CopyToAsync(dst);
            await using (var file = File.OpenRead(SetupFile))
                if (Convert.ToBase64String(await SHA512.HashDataAsync(file)) != hash) return "The CurseForge download arrived damaged, so it wasn't run.";

            RemoveOld(cfg);
            var pid = Sessions.StartAs(Sessions.ConsoleSessionId, SetupFile, "/S");
            log.LogInformation("started CurseForge {Version} setup as {Kid} (pid {Pid})", version, cfg.KidUser, pid);
            try
            {
                using var setup = Process.GetProcessById(pid);
                await setup.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(10));
            }
            catch (ArgumentException) { /* finished already */ }
            return CurseForge.Installed ? "" : "CurseForge's setup ran but the app isn't on the PC.";
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1260)   // refused by the allow-list
        {
            return "Windows hasn't picked up the new rules yet. Restart the PC once and try again.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or IOException)
        {
            log.LogWarning("CurseForge setup: {Msg}", ex.Message);
            return "CurseForge couldn't be downloaded and installed this time.";
        }
        finally
        {
            try { File.Delete(SetupFile); } catch { /* best effort */ }
            One.Release();
        }
    }

    /// <summary>Takes the old version off by hand: its own uninstaller runs from his Temp folder, which is refused.</summary>
    private static void RemoveOld(DeviceConfig cfg)
    {
        foreach (var p in Process.GetProcessesByName("CurseForge").Concat(Process.GetProcessesByName("Curse.Agent.Host")))
            using (p)
                try { p.Kill(entireProcessTree: true); p.WaitForExit(5000); } catch { /* gone, or not ours */ }
        var dir = new DirectoryInfo(CurseForge.Folder);
        if (dir.Exists) dir.Delete(recursive: (dir.Attributes & FileAttributes.ReparsePoint) == 0);   // a link: only the link itself
        var sid = ((SecurityIdentifier)new NTAccount(cfg.KidUser).Translate(typeof(SecurityIdentifier))).Value;
        using var hive = Registry.Users.OpenSubKey(sid, writable: true);
        hive?.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
    }
}
