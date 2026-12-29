using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using KidsPc.Shared;

namespace KidsPc.Shell;

/// <summary>Starts the right launcher for a catalogue game. Runs as the kid (no elevation).</summary>
public static class Launcher
{
    // GUESS: default install locations. Non-secret, so they live here rather than in device.json.
    private const string BattleNet = @"C:\Program Files (x86)\Battle.net\Battle.net.exe";
    private const string Chrome = @"C:\Program Files\Google\Chrome\Application\chrome.exe";

    /// <summary>A game, Chrome or a launcher would not start: what it was, and why. The main window tells the
    /// kid in plain words and tells his parents; Windows' own error text is never shown to him.
    /// Without the catch a tile for a launcher that isn't installed crashed the kid's screen on every press.</summary>
    public static event Action<string, Exception>? Failed;

    /// <summary>False when it would not start (and <see cref="Failed"/> has said so).</summary>
    private static bool Try(string what, Action start)
    {
        try { start(); return true; }
        catch (Exception ex)   // not installed, moved, or Windows refused: none of these should take the screen down
        {
            Failed?.Invoke(what, ex);
            return false;
        }
    }

    /// <summary>When the kid last opened something that goes through Steam or Battle.net himself. Their windows are
    /// his to see for a while after that, so <see cref="StrayWindows"/> leaves them alone.</summary>
    public static DateTimeOffset KidOpenedStoreAt { get; private set; } = DateTimeOffset.MinValue;

    /// <summary>False while his time is up and he is only finishing a game: nothing else starts (null = Chrome or a store).</summary>
    public static Func<int?, bool> MayStart { get; set; } = _ => true;

    /// <summary>He pressed a game or a store. The helper is told, so an update doesn't go in while it is still starting.</summary>
    public static event Action? Starting;

    public static bool LaunchGame(Game g)
    {
        if (!MayStart(g.Id)) return false;
        Starting?.Invoke();
        if (g.Launcher is "steam" or "battlenet" or "epic" or "minecraft") KidOpenedStoreAt = DateTimeOffset.Now;
        return Try(g.Title, () => StartGame(g));
    }

    private static void StartGame(Game g)
    {
        if (App.DemoScene is not null) return;
        switch (g.Launcher)
        {
            case "steam":
                Open($"steam://rungameid/{g.LaunchRef}");
                break;
            case "battlenet":
                Process.Start(new ProcessStartInfo(BattleNet, $"--exec=\"launch {g.LaunchRef}\"") { UseShellExecute = false });
                break;
            case "epic":
                // Straight to the launcher with its own link, like steam:// to steam.exe: the protocol may be registered
                // only for the account that installed it. silent=true keeps the launcher in the background.
                StartEpic(Epic.LaunchUri(g.LaunchRef));
                break;
            case "minecraft" when g.LaunchRef.Equals("bedrock", StringComparison.OrdinalIgnoreCase):
                // Bedrock starts straight from its own link, never through the Minecraft Launcher on the PC (Mojang's older
                // one, which shows "Incompatible with launcher" for it). Not there: the Store page to install it instead.
                // With the Store's Minecraft Launcher set up for him, Bedrock installs from its Minecraft for Windows tab.
                if (HasHandler("minecraft")) Process.Start(new ProcessStartInfo(Minecraft.BedrockUri) { UseShellExecute = true })?.Dispose();
                else if (Minecraft.StoreLauncherAppIdForMe() is { } launcher) AppActivation.Launch(launcher);
                else Open(Minecraft.BedrockStoreUri);
                break;
            case "minecraft":
                // Java has no way in from outside the launcher: it opens on his screen and he presses Play.
                StartMinecraftLauncher();
                break;
            case "gamepass":
                // launch_ref is the app's AUMID, e.g. Microsoft.MinecraftUWP_8wekyb3d8bbwe!App
                AppActivation.Launch(g.LaunchRef);
                break;
            case "direct":
                Process.Start(new ProcessStartInfo(g.LaunchRef) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(g.LaunchRef) });
                break;
        }
    }

    public static bool LaunchChrome() => MayStart(null) && Try("Chrome", () =>
    {
        if (App.DemoScene is not null) return;
        Process.Start(new ProcessStartInfo(Chrome, "--start-maximized") { UseShellExecute = false });
    });

    /// <summary>A link from chat, in Chrome. Only web addresses; Chrome's own rules decide whether the site opens.</summary>
    public static bool OpenLink(string link) => MayStart(null) && Try("Chrome", () =>
    {
        if (App.DemoScene is not null) return;
        var url = link.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + link : link;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return;
        var psi = new ProcessStartInfo(Chrome) { UseShellExecute = false };
        psi.ArgumentList.Add(u.AbsoluteUri);
        Process.Start(psi);
    });

    private const string Steam = @"C:\Program Files (x86)\Steam\steam.exe";

    /// <summary>Something the helper needs done as the kid, in his session, so a game a parent approved installs
    /// without anyone at the PC. Never shown to him; a failure only goes in the log via <see cref="Failed"/>'s caller.</summary>
    public static void RunNudge(Nudge n)
    {
        if (App.DemoScene is not null) return;
        try
        {
            switch (n.Kind)
            {
                case "steam_start" when File.Exists(Steam):
                    Process.Start(new ProcessStartInfo(Steam, "-silent") { UseShellExecute = false });
                    break;
                case "steam_restart" when File.Exists(Steam):
                    // Steam reads the games it has been given when it starts. Close it, wait, start it again in the tray.
                    _ = Task.Run(async () =>
                    {
                        Process.Start(new ProcessStartInfo(Steam, "-shutdown") { UseShellExecute = false })?.Dispose();
                        for (var i = 0; i < 30 && Process.GetProcessesByName("steam").Length > 0; i++) await Task.Delay(1000);
                        Process.Start(new ProcessStartInfo(Steam, "-silent") { UseShellExecute = false })?.Dispose();
                    });
                    break;
                case "steam_gift" when File.Exists(Steam):
                    // A parent opened the store for a gift. Steam puts its gift window up when it starts, so start it anew, on his screen.
                    _ = Task.Run(async () =>
                    {
                        Process.Start(new ProcessStartInfo(Steam, "-shutdown") { UseShellExecute = false })?.Dispose();
                        for (var i = 0; i < 30 && Process.GetProcessesByName("steam").Length > 0; i++) await Task.Delay(1000);
                        BringBack("steam");
                        Process.Start(new ProcessStartInfo(Steam) { UseShellExecute = false })?.Dispose();
                    });
                    break;
                case "steam_shutdown" when File.Exists(Steam):
                    // So a game a parent asked to remove can come off: Steam mustn't be holding its files.
                    Process.Start(new ProcessStartInfo(Steam, "-shutdown") { UseShellExecute = false })?.Dispose();
                    break;
                case "steam_install_prompt" when !string.IsNullOrWhiteSpace(n.Arg) && n.Arg.All(char.IsDigit):
                    // A free game that isn't on his Steam account yet: Steam's own Install box, which adds it in one press.
                    OpenUri($"steam://install/{n.Arg}", "Steam");
                    break;
                case "steam_signin" when File.Exists(Steam):
                    // A parent's Sign in button: Steam in the foreground, which shows its sign-in when signed out.
                    BringBack("steam");
                    Process.Start(new ProcessStartInfo(Steam) { UseShellExecute = false })?.Dispose();
                    break;
                case "battlenet_signin" when File.Exists(BattleNet):
                    BringBack("battlenet");
                    Process.Start(new ProcessStartInfo(BattleNet) { UseShellExecute = false })?.Dispose();
                    break;
                case "curseforge_start" when CurseForge.Installed:
                    // A parent's Open CurseForge button, for World of Warcraft add-ons.
                    Process.Start(new ProcessStartInfo(CurseForge.Exe) { UseShellExecute = false, WorkingDirectory = CurseForge.Folder })?.Dispose();
                    break;
                case "epic_start" when Epic.LauncherInstalled:
                    // The Epic app on his screen, so a grown-up can sign in to it (its windows stay up until they are closed).
                    BringBack("epic");
                    Process.Start(new ProcessStartInfo(Epic.LauncherExe) { UseShellExecute = false })?.Dispose();
                    break;
                case "epic_install" when Epic.LauncherInstalled && !string.IsNullOrWhiteSpace(n.Arg) && Epic.IsAppName(n.Arg):
                    // The Epic launcher's own Install box for a game a parent approved. Someone at the PC presses Install once.
                    BringBack("epic");
                    StartEpic(Epic.InstallUri(n.Arg));
                    break;
                case "minecraft_bedrock_store":
                    // Minecraft for Windows' own page in the Microsoft Store: one press of Install puts it on. With the Store's
                    // Minecraft Launcher set up for him, its Minecraft for Windows tab instead (Install there).
                    KidOpenedStoreAt = DateTimeOffset.Now;
                    if (Minecraft.StoreLauncherAppIdForMe() is { } mcLauncher) Try("the Minecraft Launcher", () => AppActivation.Launch(mcLauncher));
                    else OpenUri(Minecraft.BedrockStoreUri, "the Microsoft Store");
                    break;
                case "xbox_start":
                    // The Xbox app on his screen, to be signed in with the Microsoft account that owns his games. Not on the
                    // PC yet: its Store page, where one press of Install puts it on.
                    KidOpenedStoreAt = DateTimeOffset.Now;
                    StartXbox();
                    break;
                case "msstore_start":
                    // The Microsoft Store itself, to be signed in (person icon at the top) with the Microsoft account that owns
                    // his games: the account Windows checks game licences against ("Do you own this game or app?").
                    OpenUri("ms-windows-store://home", "the Microsoft Store");
                    break;
                case "minecraft_start":
                    // The Minecraft Launcher on his screen: for a sign-in, or to press Play/Install once so it downloads the game.
                    // Not on the PC yet: its Store page, where one press of Install puts it on.
                    KidOpenedStoreAt = DateTimeOffset.Now;
                    StartMinecraftLauncher();
                    break;
                case "battlenet_install" when File.Exists(BattleNet) && !string.IsNullOrWhiteSpace(n.Arg):
                    Process.Start(new ProcessStartInfo(BattleNet, $"--exec=\"install {n.Arg}\"") { UseShellExecute = false })?.Dispose();   // GUESS: Battle.net CLI verb
                    break;
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"nudge {n.Kind} failed: {ex.Message}"); }
    }

    /// <summary>The stores he can open from the bar, in the order they are listed, with their names.</summary>
    public static readonly (string Id, string Name)[] Stores =
        [("steam", "Steam"), ("battlenet", "Battle.net"), ("epic", "Epic Games"), ("minecraft", "Minecraft Launcher")];
    // Not the Xbox app: like the Microsoft Store it never shows under the kid screen (it needs Windows' own desktop
    // behind it; both PCs, 2026-12-18). Its sign-in is done once on the Windows desktop a parent turns on (DesktopMode).

    /// <summary>The store's program on this PC, or null when it isn't installed.</summary>
    public static string? StoreExe(string store) => store switch
    {
        "steam" => File.Exists(Steam) ? Steam : null,
        "battlenet" => File.Exists(BattleNet) ? BattleNet : null,
        "epic" => Epic.LauncherInstalled ? Epic.LauncherExe : null,
        "minecraft" => Minecraft.StoreLauncherAppIdForMe() is not null || Minecraft.OldLauncherInstalled ? Minecraft.LauncherExe : null,
        "xbox" => XboxApp.AppIdForMe(),
        _ => null,
    };

    /// <summary>The Minecraft Launcher: the Microsoft Store one (Java and Bedrock) when it is set up for him, else its Store
    /// page, where one press of Install puts it on. Not Mojang's old one even while it is still on the PC: that one keeps
    /// asking for "the New Launcher" and can't play Bedrock. On Adam's PC (2026-12-18) the Store wouldn't install the
    /// launcher as SYSTEM (0x8024001E) and winget doesn't have it, so this one press is the way it gets on.</summary>
    private static void StartMinecraftLauncher()
    {
        if (Minecraft.StoreLauncherAppIdForMe() is { } appId) AppActivation.Launch(appId);
        else Open(Minecraft.StoreLauncherStoreUri);
    }

    /// <summary>The Xbox app when it is set up for him, else its Store page.</summary>
    private static void StartXbox()
    {
        if (XboxApp.AppIdForMe() is { } appId) AppActivation.Launch(appId);
        else Open(XboxApp.StoreUri);
    }

    /// <summary>A store's own app, in front, because he picked it on the bar. Counts as his own opening, so its
    /// windows are not tidied away (see <see cref="StrayWindows"/>).</summary>
    public static bool OpenStore(string store, string name)
    {
        if (!MayStart(null)) return false;
        Starting?.Invoke();
        KidOpenedStoreAt = DateTimeOffset.Now;
        return Try(name, () =>
        {
            if (App.DemoScene is not null) return;
            if (store == "minecraft") { StartMinecraftLauncher(); return; }
            if (store == "xbox") { StartXbox(); return; }
            var exe = StoreExe(store) ?? throw new FileNotFoundException($"{name} is not installed");
            BringBack(store);
            if (store == "epic") _ = Task.Run(() => RestartEpicIfStuckAsync(exe));
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) })?.Dispose();
        });
    }

    /// <summary>A store opened on purpose: its windows stay up from now on, and one that was tidied away comes back.
    /// Starting the store's program again isn't enough for that: a running launcher believes its window is showing.</summary>
    private static void BringBack(string store)
    {
        StrayWindows.Opened(store);
        try { StrayWindows.ShowAgain([store]); }
        catch (Exception ex) { ShellLog.Write($"could not bring {store} back: {ex.Message}"); }
    }

    private static int _watchingEpic;

    /// <summary>Epic was opened but was already running. If it still has no window after 45 seconds it is stuck in the
    /// background, where every new start only hands over to the stuck one: end it and start it fresh. A download it was
    /// doing carries on from where it was.</summary>
    private static async Task RestartEpicIfStuckAsync(string exe)
    {
        if (Interlocked.Exchange(ref _watchingEpic, 1) == 1) return;
        try
        {
            var before = EpicProcesses(startedBefore: DateTime.Now.AddMinutes(-2));   // younger than that: still starting, or updating itself
            if (before.Count == 0) return;
            for (var i = 0; i < 45; i++)
            {
                if (StrayWindows.OnScreen("epic")) return;
                await Task.Delay(1000);
            }
            if (!EpicProcesses(DateTime.Now).Intersect(before).Any()) return;   // it went by itself; the new one is starting
            foreach (var pid in EpicProcesses(DateTime.Now))
                try { using var p = Process.GetProcessById(pid); p.Kill(); p.WaitForExit(5000); } catch { /* gone already */ }
            ShellLog.Write("Epic was running with no window for 45 seconds; ended it and started it again");
            StrayWindows.Opened("epic");
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) })?.Dispose();
        }
        catch (Exception ex) { ShellLog.Write($"could not restart Epic: {ex.Message}"); }
        finally { Interlocked.Exchange(ref _watchingEpic, 0); }
    }

    /// <summary>The Epic launcher's own processes on this screen (never a game's).</summary>
    private static List<int> EpicProcesses(DateTime startedBefore)
    {
        using var me = Process.GetCurrentProcess();
        var found = new List<int>();
        foreach (var p in Process.GetProcessesByName("EpicGamesLauncher"))
            using (p)
                try { if (p.SessionId == me.SessionId && p.StartTime < startedBefore) found.Add(p.Id); } catch { /* gone, or not his */ }
        return found;
    }

    /// <summary>Opens a protocol URI. steam:// goes straight to steam.exe, because the protocol is often
    /// registered only for the account that installed Steam (the parent), not for the kid.</summary>
    public static bool OpenUri(string uri, string what)
    {
        KidOpenedStoreAt = DateTimeOffset.Now;
        if (uri.StartsWith("com.epicgames.launcher://", StringComparison.OrdinalIgnoreCase)) BringBack("epic");
        else if (uri.StartsWith("steam://", StringComparison.OrdinalIgnoreCase)) BringBack("steam");
        return Try(what, () => Open(uri));
    }

    /// <summary>Steam's on-screen keyboard, which a controller can type on. Nothing happens when Steam isn't running.</summary>
    public static void ShowSteamKeyboard()
    {
        try { if (Process.GetProcessesByName("steam").Length > 0) Open("steam://open/keyboard"); }
        catch (Exception ex) { ShellLog.Write($"controller: no on-screen keyboard: {ex.Message}"); }
    }

    private static void StartEpic(string uri)
    {
        var psi = new ProcessStartInfo(Epic.LauncherExe) { UseShellExecute = false };
        psi.ArgumentList.Add(uri);
        Process.Start(psi)?.Dispose();
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryString(int flags, int str, string assoc, string? extra, System.Text.StringBuilder? output, ref uint length);

    /// <summary>Whether an app on this account handles links like "minecraft:". Opening one with no app behind it shows
    /// Windows' "You'll need a new app" box, which is never for his screen.</summary>
    private static bool HasHandler(string protocol)
    {
        const int IsProtocol = 0x1000, FriendlyAppName = 4;
        uint n = 0;
        return AssocQueryString(IsProtocol, FriendlyAppName, protocol, null, null, ref n) is 0 or 1 && n > 0;
    }

    private static void Open(string uri)
    {
        if (App.DemoScene is not null) return;
        if (uri.StartsWith("steam://", StringComparison.OrdinalIgnoreCase) && File.Exists(Steam))
            Process.Start(new ProcessStartInfo(Steam, uri) { UseShellExecute = false });
        else if (uri.StartsWith("com.epicgames.launcher://", StringComparison.OrdinalIgnoreCase) && Epic.LauncherInstalled)
            StartEpic(uri);
        else if (uri.StartsWith("ms-windows-store:", StringComparison.OrdinalIgnoreCase))
        {
            // Store pages straight to the Store app. Through the shell's link handling they failed on both kid PCs with
            // 0x80040900 (2026-12-18: Bedrock's page, the Minecraft Launcher's page, and the launcher's own "See in Xbox
            // App" did nothing): with no explorer.exe running, nothing hands the link on. Falls back to the old way.
            // Off the screen's thread: the activation waits for the Store, which can hang for minutes under the kid shell,
            // and on Adam's PC (2026-12-18 4:52 PM) that froze the home screen at a bare "Hi!" before it ever drew.
            _ = Task.Run(() =>
            {
                try { AppActivation.LaunchProtocol(StoreAumid, uri); }
                catch
                {
                    try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose(); }
                    catch (Exception ex) { Failed?.Invoke("the Microsoft Store", ex); }
                }
            });
        }
        else
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
    }

    private const string StoreAumid = "Microsoft.WindowsStore_8wekyb3d8bbwe!App";
}

/// <summary>Launches a packaged (Store / Game Pass) app without explorer.exe.</summary>
internal static class AppActivation
{
    [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, [MarshalAs(UnmanagedType.LPWStr)] string? arguments, int options, out uint processId);
        int ActivateForFile([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, IntPtr itemArray, [MarshalAs(UnmanagedType.LPWStr)] string verb, out uint processId);
        int ActivateForProtocol([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, IntPtr itemArray, out uint processId);
    }

    [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    private class ApplicationActivationManager;

    public static void Launch(string aumid)
    {
        var mgr = (IApplicationActivationManager)new ApplicationActivationManager();
        Marshal.ThrowExceptionForHR(mgr.ActivateApplication(aumid, null, 0, out _));
    }

    /// <summary>Opens a link (ms-windows-store://..., xbox://...) in that packaged app directly, without the shell's
    /// link handling (which needs explorer.exe).</summary>
    public static void LaunchProtocol(string aumid, string uri)
    {
        var iid = typeof(IShellItem).GUID;
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(uri, IntPtr.Zero, ref iid, out var item));
        try
        {
            Marshal.ThrowExceptionForHR(SHCreateShellItemArrayFromShellItem(item, typeof(IShellItemArray).GUID, out var array));
            try
            {
                var mgr = (IApplicationActivationManager)new ApplicationActivationManager();
                Marshal.ThrowExceptionForHR(mgr.ActivateForProtocol(aumid, array, out _));
            }
            finally { Marshal.Release(array); }
        }
        finally { Marshal.Release(item); }
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { }

    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray { }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindCtx, ref Guid riid, out IntPtr item);

    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHCreateShellItemArrayFromShellItem(IntPtr item, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr array);
}
