using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace KidsPc.Shell;

/// <summary>
/// Keeps store windows that the PC opened by itself off the kid's screen. When a parent approves a game, the shell
/// starts Steam (or Battle.net) in the background so it downloads the game. With no Windows taskbar or tray, Steam
/// shows its windows anyway, and on Adam's test PC they came up as blank gray boxes over the home screen that he
/// couldn't close. This hides them (the store keeps running and keeps downloading).
///
/// Never hidden: a sign-in window (a grown-up has to see it to sign in once), any store window while the helper says
/// that store needs signing in, and a store somebody opened on purpose, for as long as its window stays open. On Adam's
/// PC (2026-12-21) Epic was hidden three minutes after it was opened because games were still installing. It looked like
/// a crash, and opening Epic again didn't help: the launcher takes itself to be on screen already.
///
/// What was hidden, and what is in use, is written on the windows themselves (window properties), not kept in here:
/// a kid screen that restarts would otherwise forget a window it hid, and nothing could bring it back.
/// </summary>
internal static class StrayWindows
{
    // Process name -> store. GUESS: these are the processes that own Steam's, Battle.net's and Epic's windows.
    private static readonly Dictionary<string, string> Owners = new(StringComparer.OrdinalIgnoreCase)
    {
        ["steam"] = "steam", ["steamwebhelper"] = "steam", ["Battle.net"] = "battlenet",
        ["EpicGamesLauncher"] = "epic", ["EpicWebHelper"] = "epic",
    };

    // Words in a window title that mean a person has to type something there. GUESS at the titles.
    // "install" keeps Steam's own Install box up: the PC opens it on purpose for a free game that isn't on his account yet.
    // "on-screen keyboard" is Steam's, for typing with a controller: it was hidden the moment it opened (Adam's PC, 2026-12-24).
    private static readonly string[] SignInWords = ["sign in", "sign-in", "login", "log in", "steam guard", "verify", "install", "on-screen keyboard"];

    private const string HiddenMark = "KidsPc.Hidden", InUseMark = "KidsPc.InUse";

    /// <summary>When someone last opened a store on purpose. Its windows that show up in the next few minutes are his.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> OpenedAt = new();
    private static readonly TimeSpan OpeningTime = TimeSpan.FromMinutes(3);

    /// <summary>Someone opened this store on purpose: its windows stay up until he closes them.</summary>
    public static void Opened(string store) => OpenedAt[store] = DateTimeOffset.Now;

    /// <summary>Marks the windows of stores that are in use, so they are left alone from now on. A store is in use from
    /// when it is opened on purpose until its last marked window is gone. Called on every look, busy or not.</summary>
    public static HashSet<string> MarkInUse()
    {
        var windows = StoreWindows().Where(w => IsWindowVisible(w.Handle)).ToList();
        var inUse = windows.Where(w => GetProp(w.Handle, InUseMark) != IntPtr.Zero).Select(w => w.Store)
            .Concat(OpenedAt.Where(kv => DateTimeOffset.Now - kv.Value < OpeningTime).Select(kv => kv.Key)).ToHashSet();
        foreach (var w in windows.Where(w => inUse.Contains(w.Store))) SetProp(w.Handle, InUseMark, 1);
        return inUse;
    }

    /// <summary>Hides visible store windows nobody asked for. Returns how many it hid this time.</summary>
    public static int Tidy(ICollection<string> leaveShowing)
    {
        ShowAgain(leaveShowing);
        var inUse = MarkInUse();
        var hid = 0;
        foreach (var (h, store) in StoreWindows())
        {
            if (!IsWindowVisible(h) || leaveShowing.Contains(store) || inUse.Contains(store)) continue;
            var title = Title(h);
            if (SignInWords.Any(w => title.Contains(w, StringComparison.OrdinalIgnoreCase))) continue;
            SetProp(h, HiddenMark, 1);
            ShowWindow(h, SW_HIDE);
            ShellLog.Write($"hid a {store} window nobody opened: \"{title}\"");
            hid++;
        }
        return hid;
    }

    /// <summary>Puts back the windows of these stores that <see cref="Tidy"/> hid: someone has to sign in there, or
    /// opened the store. Returns how many came back.</summary>
    public static int ShowAgain(ICollection<string> stores)
    {
        if (stores.Count == 0) return 0;
        var shown = 0;
        foreach (var (h, store) in StoreWindows())
        {
            if (!stores.Contains(store) || GetProp(h, HiddenMark) == IntPtr.Zero) continue;
            RemoveProp(h, HiddenMark);
            if (IsWindowVisible(h)) continue;
            ShowWindow(h, SW_SHOW);
            OpenWindows.SwitchTo(h, minimiseIfInFront: false);
            ShellLog.Write($"brought back a {store} window: \"{Title(h)}\"");
            shown++;
        }
        return shown;
    }

    /// <summary>Whether this store has a window on screen (or minimised) that a person would call a window.</summary>
    public static bool OnScreen(string store) =>
        StoreWindows().Any(w => w.Store == store && IsWindowVisible(w.Handle) && Title(w.Handle).Length > 0);

    /// <summary>Every top-level window of a store's programs in this session, hidden ones too.</summary>
    private static List<(IntPtr Handle, string Store)> StoreWindows()
    {
        int session;
        using (var me = Process.GetCurrentProcess()) session = me.SessionId;
        var storeOf = new Dictionary<uint, string?>();
        var found = new List<(IntPtr, string)>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (!storeOf.TryGetValue(pid, out var store)) storeOf[pid] = store = StoreOf(pid, session);
            if (store is not null) found.Add((h, store));
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>The store (steam, battlenet, epic) whose window is in front right now, or null.</summary>
    public static string? InFront()
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero) return null;
        GetWindowThreadProcessId(h, out var pid);
        return StoreOf(pid, Process.GetCurrentProcess().SessionId);
    }

    private static string? StoreOf(uint pid, int session)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.SessionId == session && Owners.TryGetValue(p.ProcessName, out var s) ? s : null;
        }
        catch { return null; }   // gone, or not ours to look at
    }

    private static string Title(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    private const int SW_HIDE = 0, SW_SHOW = 5;
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", EntryPoint = "SetPropW", CharSet = CharSet.Unicode)] private static extern bool SetProp(IntPtr hWnd, string name, IntPtr value);
    [DllImport("user32.dll", EntryPoint = "GetPropW", CharSet = CharSet.Unicode)] private static extern IntPtr GetProp(IntPtr hWnd, string name);
    [DllImport("user32.dll", EntryPoint = "RemovePropW", CharSet = CharSet.Unicode)] private static extern IntPtr RemoveProp(IntPtr hWnd, string name);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
}
