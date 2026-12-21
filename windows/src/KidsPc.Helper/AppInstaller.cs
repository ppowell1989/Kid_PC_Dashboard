using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using KidsPc.Shared;

namespace KidsPc.Helper;

public sealed record AppStatus(string State, string Detail = "");

/// <summary>
/// Installs the launchers the hub says each PC should have (Steam, Chrome, Battle.net, Epic Games, the Minecraft Launcher), silently and
/// as SYSTEM, so nobody has to sit at the PC. Reports progress to the hub in every heartbeat.
/// </summary>
public sealed class AppInstaller(DeviceConfig cfg, EventQueue events, ILogger<AppInstaller> log)
{
    // StaysOpen: the installer opens the app when it is done instead of exiting, so it is closed for it.
    private sealed record AppDef(string Name, Func<string> InstalledPath, Func<string> DownloadUrl, string FileName, Func<string, ProcessStartInfo> Installer,
        bool StaysOpen = false, string ByHand = "", Func<ILogger, Task<string>>? Custom = null, Func<bool>? IsInstalled = null);

    private static bool Installed(AppDef def) => def.IsInstalled?.Invoke() ?? File.Exists(def.InstalledPath());

    /// <summary>What a Custom installer returns when the app is on the PC and Windows finishes it at the kid's next
    /// sign-in: shown as "installing" with this detail, not retried, and "installed" as soon as the app is there.</summary>
    public const string FinishesAtSignIn = "finishes-at-sign-in:";

    private static readonly bool Arm64 = RuntimeInformation.OSArchitecture == Architecture.Arm64;
    private static readonly string Pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static readonly string Pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

    private readonly Dictionary<string, AppDef> _defs = new()
    {
        ["steam"] = new("steam",
            () => Path.Combine(Pf86, "Steam", "steam.exe"),
            () => "https://cdn.cloudflare.steamstatic.com/client/installer/SteamSetup.exe",
            "SteamSetup.exe",
            f => new ProcessStartInfo(f, "/S")),
        ["chrome"] = new("chrome",
            () => Path.Combine(Pf, "Google", "Chrome", "Application", "chrome.exe"),
            () => Arm64
                ? "https://dl.google.com/dl/chrome/install/googlechromestandaloneenterprise_arm64.msi"
                : "https://dl.google.com/dl/chrome/install/googlechromestandaloneenterprise64.msi",
            "chrome.msi",
            f => new ProcessStartInfo("msiexec.exe", $"/i \"{f}\" /qn /norestart")),
        // Battle.net's setup has no silent switch. With a language and a folder it asks nothing, but it
        // still opens the app's sign-in window at the end, which nobody can see from a service.
        ["battlenet"] = new("battlenet",
            () => cfg.BattleNetPath,
            () => "https://downloader.battle.net/download/getInstaller?os=win&installer=Battle.net-Setup.exe",
            "Battle.net-Setup.exe",
            f => new ProcessStartInfo(f, $"--lang=enUS --installpath=\"{Path.GetDirectoryName(cfg.BattleNetPath)}\""),
            StaysOpen: true,
            ByHand: "Battle.net would not install by itself. Sign in to an admin account on this PC and install it from battle.net."),
        // Epic's NEW launcher (Patrick's choice, 2026-12-18), which installs per account: EpicSwitch downloads Epic's setup
        // and starts it as the kid, then takes the regular (whole-PC) launcher off once the new one is there.
        // A PC that already has a working Epic launcher (either one) keeps it: the setup only runs where there is none.
        // Patrick, 2026-12-18: Adam's regular launcher worked, yet Epic's setup kept popping up on his screen.
        ["epic"] = new("epic",
            () => Epic.LauncherInstalled ? Epic.LauncherExe : Path.Combine(Epic.NewFolder, "not-installed"),
            () => "",
            "",
            _ => throw new InvalidOperationException("installed by EpicSwitch"),
            ByHand: "Or install it by hand on the PC while the kid is signed in: launcher.epicgames.com.",
            Custom: l => EpicSwitch.InstallNewAsync(cfg, l),
            IsInstalled: () => Epic.LauncherInstalled),
        // Mojang's Windows installer package for the Minecraft Launcher, silent for the whole PC like Epic's. The launcher
        // then runs as the kid and keeps games in his own folders (.minecraft), so nothing else needs opening up for him.
        // The Microsoft Store's Minecraft Launcher: Java Edition and Minecraft for Windows in one app. Mojang's old installer
        // package (MinecraftInstaller.msi) only plays Java and keeps asking for "the New Launcher", so it no longer counts:
        // MinecraftLauncherSetup puts the Store one on (Gaming Services first) and the old one is taken off after.
        ["minecraft"] = new("minecraft",
            () => Minecraft.LauncherExe,
            () => "",
            "",
            _ => throw new InvalidOperationException("installed by MinecraftLauncherSetup"),
            ByHand: "",
            Custom: l => MinecraftLauncherSetup.InstallAsync(l),
            IsInstalled: Minecraft.StoreLauncherOnPc),
        // The Xbox app: a store like Steam or Epic. Signing in to it tells Windows which Microsoft account owns his Xbox and
        // Minecraft games (without it the new Minecraft Launcher asks "Do you own this game or app?").
        ["xbox"] = new("xbox",
            () => Path.Combine(Pf, "WindowsApps", "XboxApp"),
            () => "",
            "",
            _ => throw new InvalidOperationException("installed by XboxAppSetup"),
            ByHand: "",
            Custom: l => XboxAppSetup.InstallAsync(l),
            IsInstalled: XboxApp.OnPc),
        // The CurseForge app, for World of Warcraft add-ons. Only when a parent asks for it (AddOns).
        ["curseforge"] = new("curseforge",
            () => CurseForge.Exe,
            () => "",
            "",
            _ => throw new InvalidOperationException("installed by CurseForgeSetup"),
            ByHand: "",
            Custom: l => CurseForgeSetup.BringUpToDateAsync(cfg, l),
            IsInstalled: () => CurseForge.Installed),
        // Xbox Gaming Services, for Minecraft for Windows (Bedrock). Only the Store has it, so there is nothing to download
        // here: GamingServicesSetup asks winget's Store source, then winget repair, then the Store's install service.
        ["gamingservices"] = new("gamingservices",
            () => Minecraft.GamingServicesReady() ? Minecraft.GamingServicesExe() : Path.Combine(Pf, "WindowsApps", "GamingServices-not-ready"),
            () => "",
            "",
            _ => throw new InvalidOperationException("installed by GamingServicesSetup"),
            ByHand: "If it keeps failing, sign in to an admin account on this PC and install \"Gaming Services\" from the Microsoft Store.",
            Custom: l => GamingServicesSetup.InstallAsync(l)),
    };

    private bool _epicFolderReady;

    /// <summary>The Epic launcher runs as the kid, a standard account, and puts games in C:\Program Files\Epic Games,
    /// which only an admin may create or write to. So the helper makes that folder (and the launcher's records folder
    /// in ProgramData) and lets the kid's account add game folders there, once per start. GUESS: without this the launcher asks
    /// for an admin password (a Windows prompt the kid can't answer) when it installs his first game.
    /// Anything he could put there himself is still closed on sight unless a parent approved it (Enforcer).</summary>
    private void PrepareEpicFolders()
    {
        if (_epicFolderReady) return;
        _epicFolderReady = true;   // once per helper start, whatever happens: a failure is logged, not retried every poll
        try
        {
            var dirs = new[] { cfg.EpicGamesRoot, Epic.DataDir }.Select(d => Directory.CreateDirectory(d)).ToList();
            if (string.IsNullOrEmpty(cfg.KidUser)) return;
            var sid = (SecurityIdentifier)new NTAccount(cfg.KidUser).Translate(typeof(SecurityIdentifier));
            // The games folder also holds the launcher itself (and its updater, which runs elevated), so the kid gets only
            // the right to make new folders in it, on that folder alone. Windows makes him the owner of each game folder
            // he (his launcher) creates, so he can fill it, and the launcher's own folder stays admin-only.
            var root = dirs[0];
            var acl = root.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute | FileSystemRights.CreateDirectories,
                InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
            root.SetAccessControl(acl);
            // The launcher's records (install manifests, library cache) in ProgramData: his to write.
            var data = dirs[1];
            acl = data.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            data.SetAccessControl(acl);
            log.LogInformation("Epic games folder ready for {Kid}", cfg.KidUser);
        }
        catch (Exception ex) { log.LogWarning("could not prepare the Epic games folder: {Msg}", ex.Message); }
    }

    private string KidProfile()
    {
        try
        {
            var sid = ((SecurityIdentifier)new NTAccount(cfg.KidUser).Translate(typeof(SecurityIdentifier))).Value;
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}");
            if (k?.GetValue("ProfileImagePath") is string p) return Environment.ExpandEnvironmentVariables(p);
        }
        catch { }
        return Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "Users", cfg.KidUser);
    }

    private DateTimeOffset _oldMinecraftChecked = DateTimeOffset.MinValue;

    /// <summary>The Store's Minecraft Launcher is on: take Mojang's old one off once the new one is set up for the kid
    /// (which needs him signed in at least once). Checked every 10 minutes until it is gone.</summary>
    private void RetireOldMinecraftLauncher()
    {
        if (!Minecraft.OldLauncherInstalled || DateTimeOffset.Now - _oldMinecraftChecked < TimeSpan.FromMinutes(10)) return;
        _oldMinecraftChecked = DateTimeOffset.Now;
        _ = Task.Run(() =>
        {
            try
            {
                var sid = ((SecurityIdentifier)new NTAccount(cfg.KidUser).Translate(typeof(SecurityIdentifier))).Value;
                if (MinecraftLauncherSetup.RetireOldLauncher(sid, log) is { Length: > 0 } did) events.Add("app_installed", $"minecraft: {did}");
            }
            catch (Exception ex) { log.LogWarning("old Minecraft Launcher check failed: {Msg}", ex.Message); }
        });
    }

    private readonly ConcurrentDictionary<string, AppStatus> _status = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastAttempt = new();
    private readonly ConcurrentDictionary<string, bool> _inFlight = new();
    private readonly HttpClient _download = new() { Timeout = TimeSpan.FromMinutes(20) };

    public IReadOnlyDictionary<string, AppStatus> Status => _status;

    /// <summary>Called every poll. Starts at most one background install per app, retrying failures every 30 minutes.</summary>
    public void Ensure(IEnumerable<string> apps)
    {
        Epic.Profile = KidProfile();   // the new Epic launcher lives in the kid's own folder
        foreach (var name in apps)
        {
            if (!_defs.TryGetValue(name, out var def)) continue;
            // An install in flight is not done when the app's program appears: the installer is still writing,
            // and may have a window to close. InstallAsync sets the result when it is.
            if (_inFlight.ContainsKey(name)) continue;
            if (Installed(def))
            {
                _status[name] = new("installed");
                if (name == "epic") { PrepareEpicFolders(); EpicSwitch.RemoveLegacyIfNewPresent(events, log); }   // also for a launcher a parent installed by hand
                if (name == "minecraft") RetireOldMinecraftLauncher();
                continue;
            }
            if (_lastAttempt.TryGetValue(name, out var last) && DateTimeOffset.Now - last < TimeSpan.FromMinutes(30)) continue;
            if (_status.TryGetValue(name, out var cur) && cur.State == "installing") continue;   // waiting for the next sign-in to finish it

            _lastAttempt[name] = DateTimeOffset.Now;
            _status[name] = new("installing");
            _inFlight[name] = true;
            _ = Task.Run(async () => { try { await InstallAsync(def); } finally { _inFlight.TryRemove(name, out _); } });
        }
    }

    /// <summary>The kid asked for a game whose launcher is missing: get it installed soon, without letting
    /// him restart a failing install every time he taps. Returns where the launcher stands now.</summary>
    public AppStatus Want(string name)
    {
        if (!_defs.TryGetValue(name, out var def)) return new("failed", "unknown app");
        if (Installed(def) && !_inFlight.ContainsKey(name)) return _status[name] = new("installed");
        if (_status.TryGetValue(name, out var cur) && cur.State == "installing") return cur;
        var failedBefore = cur?.State == "failed";
        if (!_lastAttempt.TryGetValue(name, out var last) || DateTimeOffset.Now - last > TimeSpan.FromMinutes(5))
        {
            _lastAttempt.TryRemove(name, out _);
            Ensure([name]);
        }
        // "failed" stays the answer while a retry starts, so he is told a parent is needed rather than "a few minutes" forever.
        if (failedBefore) return new("failed", cur!.Detail);
        return _status.TryGetValue(name, out var now) ? now : new("installing");
    }

    /// <summary>Parent pressed "install" on the dashboard: try now, ignoring the retry back-off.</summary>
    public void InstallNow(string name)
    {
        _lastAttempt.TryRemove(name, out _);
        if (_status.TryGetValue(name, out var cur) && cur.State != "installed" && !_inFlight.ContainsKey(name)) _status.TryRemove(name, out _);
        Ensure([name]);
    }

    private async Task InstallAsync(AppDef def)
    {
        var dir = Path.Combine(DeviceConfig.Dir, "downloads");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, def.FileName);
        try
        {
            log.LogInformation("installing {App}", def.Name);
            if (def.Custom is { } custom)
            {
                var why = await custom(log);
                if (why.StartsWith(FinishesAtSignIn))
                {
                    _status[def.Name] = new("installing", why[FinishesAtSignIn.Length..].Trim());
                    return;
                }
                _status[def.Name] = why == "" ? new("installed") : new("failed", $"{why} {def.ByHand}".Trim());
                events.Add(why == "" ? "app_installed" : "app_install_failed", why == "" ? def.Name : $"{def.Name}: {why}");
                return;
            }
            if (def.DownloadUrl() is { Length: > 0 } url)   // an app from the Store (through winget) has nothing to download first
            {
                await using var src = await _download.GetStreamAsync(url);
                await using var dst = File.Create(file);
                await src.CopyToAsync(dst);
            }

            var psi = def.Installer(file);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using var p = Process.Start(psi)!;
            if (def.StaysOpen) await WaitThenCloseAsync(def, p);
            else await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(20));

            // Steam's /S installer exits before it finishes copying; give it a moment.
            for (var i = 0; i < 30 && !File.Exists(def.InstalledPath()); i++) await Task.Delay(2000);
            _status[def.Name] = File.Exists(def.InstalledPath())
                ? new("installed")
                : new("failed", (def.ByHand != "" ? def.ByHand + " " : "")
                    + $"(Its installer ended with code {(p.HasExited ? p.ExitCode : -1)}, but {Path.GetFileName(def.InstalledPath())} isn't on the PC.)");
            events.Add(_status[def.Name].State == "installed" ? "app_installed" : "app_install_failed", def.Name);
        }
        catch (Exception ex)
        {
            log.LogWarning("install {App} failed: {Msg}", def.Name, ex.Message);
            _status[def.Name] = new("failed", ex.Message);
            events.Add("app_install_failed", $"{def.Name}: {ex.Message}");
        }
        finally
        {
            try { File.Delete(file); } catch { /* best effort */ }
        }
    }

    /// <summary>For an installer that does not exit by itself: wait for the app to appear, let it finish
    /// writing, then close the installer and the app it opened. Only this service's own session is touched,
    /// so a launcher the kid is using is never closed.</summary>
    private async Task WaitThenCloseAsync(AppDef def, Process setup)
    {
        var giveUp = DateTimeOffset.Now + TimeSpan.FromMinutes(15);
        DateTimeOffset? exited = null;
        while (DateTimeOffset.Now < giveUp && !File.Exists(def.InstalledPath()))
        {
            // The first program may hand over to a second one and exit; allow that one a few minutes too.
            if (setup.HasExited) exited ??= DateTimeOffset.Now;
            if (exited is { } at && DateTimeOffset.Now - at > TimeSpan.FromMinutes(5)) break;
            await Task.Delay(2000);
        }
        // The app's own program appears before the last files do: wait until its folder has been quiet for a while.
        var folder = Path.GetDirectoryName(def.InstalledPath())!;
        for (var i = 0; i < 60 && File.Exists(def.InstalledPath()) && !Quiet(folder, TimeSpan.FromSeconds(20)); i++) await Task.Delay(5000);

        try { if (!setup.HasExited) setup.Kill(entireProcessTree: true); } catch { /* already gone */ }
        var mine = Process.GetCurrentProcess().SessionId;
        var appName = Path.GetFileNameWithoutExtension(def.InstalledPath());
        var appMarker = Path.DirectorySeparatorChar + Path.GetFileName(folder) + Path.DirectorySeparatorChar;   // "\Battle.net\"
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.SessionId != mine || proc.Id == Environment.ProcessId) continue;
                // The app itself, the installer, and the app's background updater (found by its folder, its name is too plain).
                var ours = proc.ProcessName.Equals(appName, StringComparison.OrdinalIgnoreCase)
                        || proc.ProcessName.Equals(Path.GetFileNameWithoutExtension(def.FileName), StringComparison.OrdinalIgnoreCase)
                        || (proc.ProcessName.Equals("Agent", StringComparison.OrdinalIgnoreCase)
                            && (proc.MainModule?.FileName ?? "").Contains(appMarker, StringComparison.OrdinalIgnoreCase));
                if (ours) proc.Kill(entireProcessTree: true);
            }
            catch { /* it ended by itself, or it is not ours to look at */ }
            finally { proc.Dispose(); }
        }
    }

    /// <summary>Nothing in the folder was written for this long.</summary>
    private static bool Quiet(string folder, TimeSpan howLong)
    {
        try
        {
            var newest = new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Select(f => f.LastWriteTimeUtc).DefaultIfEmpty(DateTime.MinValue).Max();
            return DateTime.UtcNow - newest > howLong;
        }
        catch { return true; }      // can't look: don't wait on it
    }
}
