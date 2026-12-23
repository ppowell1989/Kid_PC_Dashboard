using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using KidsPc.Shared;

namespace KidsPc.Shell;

/// <summary>The bar of open programs along the bottom of the screen (see <see cref="TaskBar"/>), and the room
/// the home screen leaves for it.</summary>
public partial class MainWindow
{
    private TaskBar? _bar;

    private void StartTaskBar()
    {
        if (_bar is not null) return;
        try
        {
            _bar = new TaskBar(home: BringToFront, homeHandle: () => new WindowInteropHelper(this).Handle) { Owner = this };
            _bar.ShownChanged += MakeRoomForBar;
            _bar.SiteSeen += async site =>
            {
                try { await _helper.GetAsync<object>(new PipeRequest("site_seen", Detail: site)); }
                catch { /* helper restarting; the parents miss one line */ }
            };
            _bar.StuckSiteChanged += StuckOnSite;
            SizeChanged += (_, _) => MakeRoomForBar();
            MakeRoomForBar();
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"task bar failed: {ex.Message}"); _bar = null; }   // the home screen works without it
    }

    /// <summary>Keeps the bottom of the home screen (the Chat button, the status line) clear of the bar.
    /// Locked, the bar is gone and the lock screen fills everything.</summary>
    private void MakeRoomForBar()
    {
        var under = _bar is { Showing: true }
            ? Math.Max(0, ActualHeight - (SystemParameters.PrimaryScreenHeight - TaskBar.BarHeight))
            : 0;
        if (Root.Margin.Bottom != under) Root.Margin = new Thickness(0, 0, 0, under);
    }

    /// <summary>Maximised, the home screen covers the whole monitor, including the strip the bar reserves, so the
    /// lock screen still covers everything when the bar is hidden. (WPF would otherwise stop at the work area.)</summary>
    private void CoverWholeScreen()
    {
        var src = HwndSource.FromHwnd(new WindowInteropHelper(this).EnsureHandle());
        src?.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
        {
            if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;
            var mon = MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (mon == IntPtr.Zero || !GetMonitorInfo(mon, ref mi)) return IntPtr.Zero;
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(l);
            // Position is relative to the monitor's work area; size is the full monitor.
            mmi.ptMaxPosition.X = mi.rcMonitor.Left - mi.rcWork.Left;
            mmi.ptMaxPosition.Y = mi.rcMonitor.Top - mi.rcWork.Top;
            mmi.ptMaxSize.X = mi.rcMonitor.Right - mi.rcMonitor.Left;
            mmi.ptMaxSize.Y = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
            mmi.ptMaxTrackSize = mmi.ptMaxSize;
            Marshal.StructureToPtr(mmi, l, false);
            handled = true;
            return IntPtr.Zero;
        });
    }

    private const int WM_GETMINMAXINFO = 0x24;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct MINMAXINFO { public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
}
