using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KidsPc.Shell;

/// <summary>A program window the kid can switch to from the bar along the bottom of his screen.</summary>
public sealed record OpenWindow(IntPtr Handle, string Title, string Process, ImageSource? Icon, string Glyph);

/// <summary>
/// The kid's own program windows (games, Chrome, Steam, Battle.net, Epic), for <see cref="TaskBar"/>. Only windows
/// a person would call a program: visible, with a title, not a tool palette or pop-up, not cloaked by Windows.
/// Windows' own panels (Start, search, settings, the file explorer, consoles) are never listed: the helper closes
/// most of them anyway, and the bar must not become a way back to them. The shell's own windows are left out too;
/// the bar has its own Home button.
/// </summary>
internal static class OpenWindows
{
    // Windows' own pieces, and the tools the helper closes (GameLibrary.EscapeTools). Never a button on his bar.
    private static readonly HashSet<string> NeverListed = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SearchApp", "SearchUI", "TextInputHost",
        "LockApp", "LogonUI", "SystemSettings", "SystemSettingsAdminFlows", "control", "Taskmgr", "mmc", "regedit", "cmd", "conhost",
        "OpenConsole", "WindowsTerminal", "powershell", "pwsh", "powershell_ise", "SecHealthUI", "smartscreen", "consent",
        "CredentialUIBroker", "PickerHost", "ShellHost", "Widgets", "WidgetService", "PhoneExperienceHost", "GameBar",
        "GameBarFTServer", "ctfmon", "dwm", "rundll32", "dllhost", "msedge", "WinStore.App",
    };

    private static readonly int Me = Environment.ProcessId;

    /// <summary>In the order Windows keeps them: the one he used last first. The bar sorts them itself.</summary>
    public static List<OpenWindow> List()
    {
        var session = Process.GetCurrentProcess().SessionId;
        var names = new Dictionary<uint, (string Name, string? Path)?>();
        var found = new List<OpenWindow>();
        EnumWindows((h, _) =>
        {
            try
            {
                if (!IsWindowVisible(h) || IsCloaked(h)) return true;
                var ex = (long)GetWindowLongPtr(h, GWL_EXSTYLE);
                var appWindow = (ex & WS_EX_APPWINDOW) != 0;
                if (!appWindow && ((ex & WS_EX_TOOLWINDOW) != 0 || (ex & WS_EX_NOACTIVATE) != 0 || GetWindow(h, GW_OWNER) != IntPtr.Zero)) return true;
                var title = Title(h);
                if (title.Length == 0) return true;
                GetWindowThreadProcessId(h, out var pid);
                if (pid == Me) return true;
                if (!names.TryGetValue(pid, out var who)) names[pid] = who = Describe(pid, session);
                if (who is not { } w || NeverListed.Contains(w.Name)) return true;
                if (!WindowIcons.TryGetValue(h, out var icon)) WindowIcons[h] = icon = IconOf(h, w.Path);
                found.Add(new OpenWindow(h, title, w.Name, icon, GlyphFor(w.Name)));
            }
            catch { /* a window that went away while we looked */ }
            return true;
        }, IntPtr.Zero);
        foreach (var gone in WindowIcons.Keys.Where(h => found.All(w => w.Handle != h)).ToList()) WindowIcons.Remove(gone);
        return found;
    }

    /// <summary>The window he is using now, if it is one of the listed kind (else zero).</summary>
    public static IntPtr Foreground() => GetForegroundWindow();

    /// <summary>Bring a window to the front, the way a taskbar button does. Pressing the button of the window that is
    /// already in front puts it down (minimises it), like Windows' own taskbar.</summary>
    public static void SwitchTo(IntPtr h, bool minimiseIfInFront)
    {
        if (!IsWindow(h)) return;
        if (minimiseIfInFront && GetForegroundWindow() == h && !IsIconic(h)) { ShowWindow(h, SW_MINIMIZE); return; }
        if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
        if (!SetForegroundWindow(h))
        {
            // Windows only lets the program the person last clicked hand over the front. The bar was clicked, so this
            // normally works first time; if not, borrow the input queue of the window in front for a moment.
            var fg = GetWindowThreadProcessId(GetForegroundWindow(), out _);
            var mine = GetCurrentThreadId();
            if (fg != mine && AttachThreadInput(mine, fg, true))
            {
                SetForegroundWindow(h);
                AttachThreadInput(mine, fg, false);
            }
        }
    }

    /// <summary>Puts every program window down (a parent paused the PC) and returns the ones that were up, front one first.
    /// Never waits for a program: one that is busy goes down when it gets to it.</summary>
    public static List<IntPtr> PutAllDown()
    {
        var up = List().Select(w => w.Handle).Where(h => !IsIconic(h)).ToList();
        var front = GetForegroundWindow();
        if (FullScreenInFront() && !up.Contains(front)) up.Insert(0, front);   // a game whose window has no title
        foreach (var h in up) ShowWindowAsync(h, SW_MINIMIZE);
        return up;
    }

    /// <summary>Brings those windows back as they were (full screen or maximised included), the front one last.</summary>
    public static void BringBack(IReadOnlyList<IntPtr> windows)
    {
        foreach (var h in windows.Reverse())
            if (IsWindow(h) && IsIconic(h)) ShowWindowAsync(h, SW_RESTORE);
    }

    /// <summary>Windows' own "not responding": the window hasn't taken a message for about 5 seconds.</summary>
    public static bool IsHung(IntPtr h) => h != IntPtr.Zero && IsWindow(h) && IsHungAppWindow(h);

    /// <summary>How a <see cref="CloseAsync"/> went.</summary>
    public enum Closed { Gone, Ended, StillThere }

    /// <summary>Closes a program window he picked: asks it nicely first (so a game can save), and ends the program if
    /// it doesn't go within a few seconds or is frozen. Only windows <see cref="List"/> would show: never the shell,
    /// never Windows' own parts.</summary>
    public static async Task<Closed> CloseAsync(IntPtr h)
    {
        if (!IsWindow(h)) return Closed.Gone;
        GetWindowThreadProcessId(h, out var pid);
        if (pid == Me || pid == 0) return Closed.StillThere;
        string? name = null;
        try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; } catch { return Closed.Gone; }
        if (name is null || NeverListed.Contains(name)) return Closed.StillThere;
        if (!IsHungAppWindow(h))
        {
            PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500);
                if (!IsWindow(h) || !IsWindowVisible(h)) return Closed.Gone;
            }
        }
        try
        {
            using var p = Process.GetProcessById((int)pid);
            p.Kill(entireProcessTree: false);
            p.WaitForExit(5000);
            return Closed.Ended;
        }
        catch { return IsWindow(h) ? Closed.StillThere : Closed.Gone; }
    }

    /// <summary>Puts one of the shell's own windows in front even over a game in full screen, when the key press that
    /// asked for it went to the game (Windows normally refuses to let a program in the back take the front).</summary>
    public static void ForceToFront(IntPtr mine)
    {
        var fg = GetForegroundWindow();
        var fgThread = GetWindowThreadProcessId(fg, out _);
        var me = GetCurrentThreadId();
        var attached = fgThread != me && fgThread != 0 && AttachThreadInput(me, fgThread, true);
        try
        {
            if (IsIconic(mine)) ShowWindow(mine, SW_RESTORE);
            BringWindowToTop(mine);
            SetForegroundWindow(mine);
        }
        finally { if (attached) AttachThreadInput(me, fgThread, false); }
    }

    /// <summary>Nothing on the screen has the keyboard: the window in front is a store's and hidden (Steam in the
    /// background, a window <see cref="StrayWindows"/> put away), or there is none. A controller then does nothing at all,
    /// because its keys go to a window nobody can see. Seen on Adam's PC, 2026-12-24.</summary>
    public static bool FrontIsLost()
    {
        var h = GetForegroundWindow();
        return h == IntPtr.Zero || (!IsWindowVisible(h) && StrayWindows.InFront() is not null);
    }

    /// <summary>Gives the front back to what he sees on top: one of his programs, else the home screen.</summary>
    public static void FindFront(IntPtr home)
    {
        var his = List().Where(w => !IsIconic(w.Handle)).Select(w => w.Handle).ToHashSet();
        var top = home;
        EnumWindows((h, _) =>
        {
            if (h != home && !his.Contains(h)) return true;
            top = h;
            return false;
        }, IntPtr.Zero);
        ForceToFront(top);
    }

    /// <summary>A picture of the main screen as it is now, for "Get help". Null if Windows won't give one.</summary>
    public static System.Windows.Media.Imaging.BitmapSource? Screenshot()
    {
        var w = GetSystemMetrics(SM_CXSCREEN);
        var h = GetSystemMetrics(SM_CYSCREEN);
        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return null;
        var mem = CreateCompatibleDC(screen);
        var bmp = CreateCompatibleBitmap(screen, w, h);
        var old = SelectObject(mem, bmp);
        try
        {
            if (!BitBlt(mem, 0, 0, w, h, screen, 0, 0, SRCCOPY | CAPTUREBLT)) return null;
            var img = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            img.Freeze();
            return img;
        }
        catch { return null; }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(bmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    /// <summary>True when the window in front covers the whole screen (a game in full screen, a video): the bar
    /// then gets out of the way, like Windows' own taskbar does.</summary>
    public static bool FullScreenInFront()
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero || h == GetShellWindow() || h == GetDesktopWindow()) return false;
        GetWindowThreadProcessId(h, out var pid);
        if (pid == Me) return false;
        if (!GetWindowRect(h, out var r)) return false;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST), ref mi)) return false;
        return r.Left <= mi.rcMonitor.Left && r.Top <= mi.rcMonitor.Top && r.Right >= mi.rcMonitor.Right && r.Bottom >= mi.rcMonitor.Bottom;
    }

    /// <summary>Tells Windows the bottom strip of the main screen is the bar's, so maximised windows (Chrome, Steam)
    /// stop above it instead of under it. Without Windows' own taskbar nobody else does this. Pixels, not WPF units.</summary>
    public static void ReserveBottom(int pixels)
    {
        var w = GetSystemMetrics(SM_CXSCREEN);
        var h = GetSystemMetrics(SM_CYSCREEN);
        var area = new RECT { Left = 0, Top = 0, Right = w, Bottom = Math.Max(h / 2, h - pixels) };
        SystemParametersInfo(SPI_SETWORKAREA, 0, ref area, SPIF_SENDCHANGE);
    }

    /// <summary>Without Windows' own taskbar, a minimised window turns into a small title strip in the bottom corner.
    /// Tell Windows to hide minimised windows instead, as Explorer does: the bar's button brings them back.</summary>
    public static void HideMinimised()
    {
        var mm = new MINIMIZEDMETRICS { cbSize = Marshal.SizeOf<MINIMIZEDMETRICS>() };
        if (!SystemParametersInfo(SPI_GETMINIMIZEDMETRICS, mm.cbSize, ref mm, 0) || (mm.iArrange & ARW_HIDE) != 0) return;
        mm.iArrange |= ARW_HIDE;
        SystemParametersInfo(SPI_SETMINIMIZEDMETRICS, mm.cbSize, ref mm, SPIF_SENDCHANGE);
    }

    private static string GlyphFor(string process) => process.ToLowerInvariant() switch
    {
        "chrome" => "",                                           // globe
        "steam" or "steamwebhelper" or "battle.net" or "epicgameslauncher" or "epicwebhelper" => "",   // shopping bag
        _ => "",                                                  // game controller
    };

    private static (string, string?)? Describe(uint pid, int session)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            if (p.SessionId != session) return null;
            return (p.ProcessName, ImagePath(pid));
        }
        catch { return null; }   // gone, or not ours to look at
    }

    private static string? ImagePath(uint pid)
    {
        var hp = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hp == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            var len = sb.Capacity;
            return QueryFullProcessImageName(hp, 0, sb, ref len) ? sb.ToString() : null;
        }
        finally { CloseHandle(hp); }
    }

    private static readonly Dictionary<IntPtr, ImageSource?> WindowIcons = [];   // looked up once per window, not every second
    private static readonly Dictionary<string, ImageSource?> FileIcons = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The window's own icon, else the icon in its program file, else none (the bar draws a glyph).</summary>
    private static ImageSource? IconOf(IntPtr h, string? path)
    {
        var hi = IntPtr.Zero;
        if (SendMessageTimeout(h, WM_GETICON, (IntPtr)ICON_BIG, IntPtr.Zero, SMTO_ABORTIFHUNG, 100, out var big) != IntPtr.Zero) hi = big;
        if (hi == IntPtr.Zero && SendMessageTimeout(h, WM_GETICON, (IntPtr)ICON_SMALL2, IntPtr.Zero, SMTO_ABORTIFHUNG, 100, out var small) != IntPtr.Zero) hi = small;
        if (hi == IntPtr.Zero) hi = GetClassLongPtr(h, GCLP_HICON);
        if (hi != IntPtr.Zero)
        {
            try
            {
                var img = Imaging.CreateBitmapSourceFromHIcon(hi, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                img.Freeze();
                return img;
            }
            catch { /* fall through to the file's icon */ }
        }
        return FileIcon(path);
    }

    /// <summary>The icon inside a program file, loaded once. Null when there is none or the file is missing.</summary>
    public static ImageSource? FileIcon(string? path)
    {
        if (path is null || !File.Exists(path)) return null;
        if (FileIcons.TryGetValue(path, out var cached)) return cached;
        ImageSource? fromFile = null;
        var icons = new IntPtr[1];
        if (ExtractIconEx(path, 0, icons, null, 1) > 0 && icons[0] != IntPtr.Zero)
        {
            try
            {
                var img = Imaging.CreateBitmapSourceFromHIcon(icons[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                img.Freeze();
                fromFile = img;
            }
            catch { /* no icon then */ }
            finally { DestroyIcon(icons[0]); }
        }
        return FileIcons[path] = fromFile;
    }

    private static bool IsCloaked(IntPtr h) =>
        DwmGetWindowAttribute(h, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static string Title(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString().Trim();
    }

    private static IntPtr GetWindowLongPtr(IntPtr h, int i) => IntPtr.Size == 8 ? GetWindowLongPtr64(h, i) : (IntPtr)GetWindowLong32(h, i);
    private static IntPtr GetClassLongPtr(IntPtr h, int i) => IntPtr.Size == 8 ? GetClassLongPtr64(h, i) : (IntPtr)GetClassLong32(h, i);

    private const int GWL_EXSTYLE = -20, GCLP_HICON = -14, GW_OWNER = 4;
    private const long WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000, WS_EX_NOACTIVATE = 0x8000000;
    private const int SW_MINIMIZE = 6, SW_RESTORE = 9;
    private const int WM_CLOSE = 0x10, SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000;
    private const int WM_GETICON = 0x7F, ICON_BIG = 1, ICON_SMALL2 = 2, SMTO_ABORTIFHUNG = 2;
    private const int DWMWA_CLOAKED = 14;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, MONITOR_DEFAULTTONEAREST = 2;
    private const int SM_CXSCREEN = 0, SM_CYSCREEN = 1, SPI_SETWORKAREA = 0x2F, SPIF_SENDCHANGE = 2;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MINIMIZEDMETRICS { public int cbSize, iWidth, iHorzGap, iVertGap, iArrange; }
    private const int SPI_GETMINIMIZEDMETRICS = 0x2B, SPI_SETMINIMIZEDMETRICS = 0x2C, ARW_HIDE = 0x8;
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint attachTo, bool on);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr64(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong32(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] private static extern IntPtr GetClassLongPtr64(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "GetClassLongW")] private static extern uint GetClassLong32(IntPtr h, int i);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr w, IntPtr l, int flags, int timeout, out IntPtr result);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(int action, int param, ref RECT rect, int flags);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(int action, int param, ref MINIMIZEDMETRICS mm, int flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint ExtractIconEx(string file, int index, IntPtr[]? large, IntPtr[]? small, uint n);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr hp, int flags, StringBuilder name, ref int size);
}
