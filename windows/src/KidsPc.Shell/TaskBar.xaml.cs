using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace KidsPc.Shell;

/// <summary>
/// A bar along the bottom of the kid's screen, like a small taskbar: a Home button back to his games, a button for
/// each program he has open (a game, Chrome, Steam, Battle.net, Epic) so he can switch between them, his time left
/// and the clock. Without it, the only way between programs was Alt+Tab, and a launcher that went behind a game
/// looked like it had closed.
///
/// Lockdown stays as it was: the bar lists only his own program windows (see <see cref="OpenWindows"/>), never
/// Windows' panels, and it has no Start menu, search, tray, file explorer or settings. It hides while the PC is
/// locked, and gets out of the way of a game in full screen.
/// </summary>
public partial class TaskBar : Window
{
    /// <summary>Height of the bar in WPF units. The kid screen leaves this much room at the bottom.</summary>
    public const double BarHeight = 64;

    private const double MaxButtonWidth = 250, MinButtonWidth = 64;

    private readonly Action _home;
    private readonly Func<IntPtr> _homeHandle;
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly List<IntPtr> _order = [];        // first opened first, so buttons don't jump around
    private string _sig = "";
    private bool _locked = true;   // until the kid screen says he has time: the bar never flashes up over a lock

    /// <summary>The bar's Help button, or a program in front that has stopped responding (its window; zero for Help).</summary>
    public event Action<IntPtr>? HelpRequested;

    /// <summary>"Close" on a program's button (right-click).</summary>
    public event Action<IntPtr, string>? CloseRequested;

    private IntPtr _hungWindow;
    private DateTime _hungSince;
    private readonly HashSet<IntPtr> _hungShown = [];

    private void AskHelp(object s, RoutedEventArgs e) => HelpRequested?.Invoke(IntPtr.Zero);

    /// <summary>A game in front that has stopped responding for 10 seconds brings up "Something stuck?" by itself,
    /// once per window, so he isn't left staring at a frozen picture.</summary>
    private void WatchForFreeze(IntPtr front)
    {
        if (front == IntPtr.Zero || front == _homeHandle() || !OpenWindows.IsHung(front)) { _hungWindow = IntPtr.Zero; return; }
        if (front != _hungWindow) { _hungWindow = front; _hungSince = DateTime.Now; return; }
        if (DateTime.Now - _hungSince < TimeSpan.FromSeconds(10) || !_hungShown.Add(front)) return;
        HelpRequested?.Invoke(front);
    }

    /// <summary>Raised when the bar shows or hides, so the kid screen can make room for it.</summary>
    public event Action? ShownChanged;

    public bool Showing => IsVisible;

    public TaskBar(Action home, Func<IntPtr> homeHandle)
    {
        _home = home;
        _homeHandle = homeHandle;
        InitializeComponent();
        Place();
        SourceInitialized += (_, _) =>
        {
            // Clicking the bar must not take the front away from the program he is switching from or to,
            // and the bar itself is not a program to Alt+Tab to.
            var h = new WindowInteropHelper(this).Handle;
            SetWindowLongPtr(h, GWL_EXSTYLE, (IntPtr)((long)GetWindowLongPtr(h, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
            Reserve();
        };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.BeginInvoke(() => { Place(); Reserve(); });
        IsVisibleChanged += (_, _) => ShownChanged?.Invoke();
        _tick.Tick += (_, _) => Refresh();
        _tick.Start();
        Refresh();
    }

    /// <summary>While locked the bar is gone: nothing to switch to until there is time again.</summary>
    public void SetLocked(bool locked)
    {
        if (_locked == locked) return;
        _locked = locked;
        Refresh();
    }

    /// <summary>His time left, as the home screen shows it, with the same green / amber / red.</summary>
    public void SetTime(string text, string fuelKey)
    {
        TimeText.Text = text.Length == 0 || text == "--" ? "" : $"{text} left";
        TimeDot.SetResourceReference(Border.BackgroundProperty, fuelKey);
    }

    private string _storesSig = "";
    private List<string> _stores = [];
    private DateTime _storesClosedAt = DateTime.MinValue;

    /// <summary>The stores a parent turned on for this PC (the hub's managed_apps). Only those that are on the PC are
    /// offered; with none, the Stores button isn't there.</summary>
    public void SetStores(IEnumerable<string>? enabled)
    {
        var on = new HashSet<string>(enabled ?? [], StringComparer.OrdinalIgnoreCase);
        _stores = Launcher.Stores.Where(st => on.Contains(st.Id) && (App.DemoScene is not null || Launcher.StoreExe(st.Id) is not null))
            .Select(st => st.Id).ToList();
        var sig = string.Join(",", _stores);
        if (sig == _storesSig) return;
        _storesSig = sig;
        StoresSlot.Visibility = _stores.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_stores.Count == 0) StoresPopup.IsOpen = false;
        StoresList.Children.Clear();
        foreach (var id in _stores)
        {
            var name = Launcher.Stores.First(st => st.Id == id).Name;
            var exe = App.DemoScene is null ? Launcher.StoreExe(id) : null;
            var b = Item(name, OpenWindows.FileIcon(exe), StoreGlyph(id), false, () =>
            {
                StoresPopup.IsOpen = false;
                Launcher.OpenStore(id, name);
            });
            b.Margin = new Thickness(0, 0, 0, 6);
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.ToolTip = $"Open {name}";
            StoresList.Children.Add(b);
        }
    }

    private static string StoreGlyph(string id) => id switch
    {
        "minecraft" => "\uE80F",   // a house: build
        _ => "\uE7BF",             // shopping bag
    };

    /// <summary>Opens the list for screenshots (demo scene "stores").</summary>
    public void ShowStores() { if (_stores.Count > 0) { StoresPopup.IsOpen = true; StoresButton.Tag = "on"; StoresArrow.Text = "\uE70D"; } }

    private void ToggleStores(object s, RoutedEventArgs e)
    {
        // A click on the button while the list is open first closes it (it closes on any click outside itself):
        // don't open it straight back up.
        if (DateTime.Now - _storesClosedAt < TimeSpan.FromMilliseconds(300)) return;
        if (StoresPopup.IsOpen) { StoresPopup.IsOpen = false; return; }
        ShowStores();
    }

    private void StoresClosed(object? s, EventArgs e)
    {
        _storesClosedAt = DateTime.Now;
        StoresButton.Tag = null;
        StoresArrow.Text = "\uE70E";
    }

    private void Place()
    {
        Left = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = BarHeight;
        Top = SystemParameters.PrimaryScreenHeight - BarHeight;
    }

    /// <summary>Maximised programs stop above the bar. Not in demo runs: those must not change the machine.</summary>
    private void Reserve()
    {
        if (App.DemoScene is not null) return;
        try { OpenWindows.ReserveBottom((int)Math.Ceiling(BarHeight * VisualTreeHelper.GetDpi(this).DpiScaleY)); }
        catch { /* the bar still works; a maximised window just sits under it */ }
    }

    private void Refresh()
    {
        ClockText.Text = DateTime.Now.ToString("h:mm tt");
        if (_locked) { StoresPopup.IsOpen = false; if (IsVisible) Hide(); return; }
        if (!IsVisible) Show();
        if (App.DemoScene is null)
        {
            // A game in full screen has the whole screen, as with Windows' own taskbar. He gets back with Alt+Tab,
            // or by leaving full screen.
            var full = false;
            try { full = OpenWindows.FullScreenInFront(); } catch { /* keep the bar up */ }
            if (Topmost == full) Topmost = !full;
        }
        Rebuild();
    }

    private void Rebuild()
    {
        List<OpenWindow> open;
        IntPtr front;
        if (App.DemoScene is not null) { open = DemoWindows; front = IntPtr.Zero; }
        else
        {
            try { open = OpenWindows.List(); front = OpenWindows.Foreground(); }
            catch { return; }
            try { WatchForFreeze(front); } catch { /* only a convenience */ }
        }
        var voice = Application.Current.Windows.OfType<VoiceWindow>().FirstOrDefault(w => w.IsVisible);

        _order.RemoveAll(h => open.All(w => w.Handle != h));
        foreach (var w in open.Where(w => !_order.Contains(w.Handle)).Reverse()) _order.Add(w.Handle);   // Windows lists newest first
        var shown = _order.Select(h => open.First(w => w.Handle == h)).ToList();
        var voiceHandle = voice is null ? IntPtr.Zero : new WindowInteropHelper(voice).Handle;
        var voiceInFront = voice is not null && front == voiceHandle;
        var homeInFront = !voiceInFront && (App.DemoScene is not null || front == _homeHandle() || front == IntPtr.Zero);

        var sig = string.Join("|", shown.Select(w => $"{w.Handle}:{w.Title}:{w.Handle == front}")) + $"|voice:{voice is not null}:{voiceInFront}|home:{homeInFront}";
        if (sig == _sig) return;
        _sig = sig;

        HomeButton.Tag = homeInFront ? "on" : null;
        Programs.Children.Clear();
        if (voice is not null)
            Programs.Children.Add(Item("Voice chat", null, "", front == voiceHandle, () =>
            {
                if (voice.WindowState == WindowState.Minimized) voice.WindowState = WindowState.Normal;
                voice.Activate();
            }));
        foreach (var w in shown)
        {
            var h = w.Handle;
            var b = Item(w.Title, w.Icon, w.Glyph, h == front, () =>
            {
                if (App.DemoScene is null) OpenWindows.SwitchTo(h, minimiseIfInFront: true);
            });
            // Right-click: close it (a frozen game, or one he's done with).
            var title = w.Title;
            var close = new MenuItem { Header = $"Close {title}" };
            close.Click += (_, _) => CloseRequested?.Invoke(h, title);
            b.ContextMenu = new ContextMenu { Items = { close } };
            b.ToolTip = $"{title} (right-click to close)";
            Programs.Children.Add(b);
        }
        SizeButtons();
    }

    private Button Item(string title, ImageSource? icon, string glyph, bool inFront, Action click)
    {
        var row = new DockPanel();
        FrameworkElement pic = icon is not null
            ? new Image { Source = icon, Width = 24, Height = 24, Stretch = Stretch.Uniform }
            : new TextBlock { Text = glyph, FontSize = 19 };
        if (pic is TextBlock g) g.SetResourceReference(TextBlock.FontFamilyProperty, "Icons");
        pic.VerticalAlignment = VerticalAlignment.Center;
        pic.Margin = new Thickness(0, 1, 10, 0);
        RenderOptions.SetBitmapScalingMode(pic, BitmapScalingMode.HighQuality);
        DockPanel.SetDock(pic, Dock.Left);
        row.Children.Add(pic);
        row.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var b = new Button
        {
            Content = row, Height = 46, Padding = new Thickness(14, 0, 14, 0), FontSize = 15, Margin = new Thickness(0, 0, 6, 0),
            HorizontalContentAlignment = HorizontalAlignment.Left, Tag = inFront ? "on" : null, ToolTip = title,
        };
        b.SetResourceReference(StyleProperty, "Nav");
        b.Click += (_, _) => click();
        return b;
    }

    private void LaneResized(object s, SizeChangedEventArgs e) => SizeButtons();

    /// <summary>Each button as wide as its name up to a limit; narrower for everyone when many are open.</summary>
    private void SizeButtons()
    {
        var n = Programs.Children.Count;
        if (n == 0) return;
        var each = Math.Clamp(ProgramsLane.ActualWidth / n - 6, MinButtonWidth, MaxButtonWidth);
        foreach (var b in Programs.Children.OfType<Button>()) b.MaxWidth = each;
    }

    /// <summary>What the bar shows in demo runs (screenshots): a game, Chrome and Steam open.</summary>
    private static readonly List<OpenWindow> DemoWindows =
    [
        new((IntPtr)101, "Steam", "steamwebhelper", null, ""),
        new((IntPtr)102, "Brawlhalla", "Brawlhalla", null, ""),
        new((IntPtr)103, "Building a rocket - Google Chrome", "chrome", null, ""),
    ];

    private void GoHome(object s, RoutedEventArgs e) => _home();

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_NOACTIVATE = 0x8000000, WS_EX_TOOLWINDOW = 0x80;
    private static IntPtr GetWindowLongPtr(IntPtr h, int i) => IntPtr.Size == 8 ? GetWindowLongPtr64(h, i) : (IntPtr)GetWindowLong32(h, i);
    private static void SetWindowLongPtr(IntPtr h, int i, IntPtr v) { if (IntPtr.Size == 8) SetWindowLongPtr64(h, i, v); else SetWindowLong32(h, i, (int)v); }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr64(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong32(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr64(IntPtr h, int i, IntPtr v);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong32(IntPtr h, int i, int v);
}
