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

    /// <summary>A Chrome window that shows only a site's name, which is what a page that didn't open looks like.</summary>
    public event Action<string>? SiteSeen;

    private readonly Dictionary<IntPtr, string> _siteIn = [];   // the site each Chrome window was last seen stuck on

    private void WatchForBlockedSites(List<OpenWindow> open)
    {
        foreach (var gone in _siteIn.Keys.Where(h => open.All(w => w.Handle != h)).ToList()) _siteIn.Remove(gone);
        foreach (var w in open.Where(w => w.Process.Equals("chrome", StringComparison.OrdinalIgnoreCase)))
        {
            if (KidsPc.Shared.BlockedSites.SiteInTitle(w.Title) is not { } site) { _siteIn.Remove(w.Handle); continue; }
            if (_siteIn.GetValueOrDefault(w.Handle) == site) continue;
            _siteIn[w.Handle] = site;
            SiteSeen?.Invoke(site);
        }
    }

    /// <summary>The site of the page that didn't open in the Chrome window he is looking at; null once he looks at
    /// anything else.</summary>
    public event Action<string?>? StuckSiteChanged;

    private string? _stuckSite;

    private void WatchStuckSite(List<OpenWindow> open, IntPtr front)
    {
        if (SiteCard.Is(front)) return;   // he is typing in the card about that page
        var w = open.FirstOrDefault(w => w.Handle == front && w.Process.Equals("chrome", StringComparison.OrdinalIgnoreCase));
        var site = w is null ? null : KidsPc.Shared.BlockedSites.SiteInTitle(w.Title);
        if (site == _stuckSite) return;
        _stuckSite = site;
        StuckSiteChanged?.Invoke(site);
    }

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
    public void SetTime(string text, string fuelKey, bool raw = false)
    {
        TimeText.Text = raw ? text : text.Length == 0 || text == "--" ? "" : $"{text} left";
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

    /// <summary>During the Christmas tour the Stores button waits, so the tour is the only way on. Sound and Help keep working.</summary>
    public void HoldStores(bool hold)
    {
        if (hold) StoresPopup.IsOpen = false;
        StoresSlot.IsEnabled = !hold;
        StoresSlot.Opacity = hold ? 0.35 : 1;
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

    /// <summary>The list that is open above the bar (Stores or Sound), for the controller; null when neither is.</summary>
    public FrameworkElement? OpenList => (StoresPopup.IsOpen ? StoresPopup : SoundPopup.IsOpen ? SoundPopup : null)?.Child as FrameworkElement;

    /// <summary>Closes that list. False when none was open.</summary>
    public bool CloseLists()
    {
        if (OpenList is null) return false;
        StoresPopup.IsOpen = SoundPopup.IsOpen = false;
        return true;
    }

    private void StoresClosed(object? s, EventArgs e)
    {
        _storesClosedAt = DateTime.Now;
        StoresButton.Tag = null;
        StoresArrow.Text = "\uE70E";
    }

    // ------------------------------------------------------------------ sound and devices

    private DateTime _soundClosedAt = DateTime.MinValue;
    private bool _settingVolume;

    private void ToggleSound(object s, RoutedEventArgs e)
    {
        if (DateTime.Now - _soundClosedAt < TimeSpan.FromMilliseconds(300)) return;
        if (SoundPopup.IsOpen) { SoundPopup.IsOpen = false; return; }
        ShowSound();
    }

    /// <summary>Opens the Sound list (also the demo scene "sound").</summary>
    public void ShowSound()
    {
        SoundNote.Text = "Turn the controller or headset on and hold its pairing button first.";
        FillSound();
        SoundPopup.IsOpen = true;
        SoundButton.Tag = "on";
    }

    private void SoundClosed(object? s, EventArgs e) { _soundClosedAt = DateTime.Now; SoundButton.Tag = null; }

    private void FillSound()
    {
        var demo = App.DemoScene is not null;
        var vol = demo ? 0.6f : Sound.Volume;
        var muted = !demo && Sound.Muted;
        _settingVolume = true;
        VolumeSlider.IsEnabled = vol is not null;
        VolumeSlider.Value = Math.Round((vol ?? 0) * 100);
        _settingVolume = false;
        ShowVolume(muted);
        Devices(OutputList, demo ? [new("a", "Headset (USB)", true), new("b", "Speakers (Realtek Audio)", false)] : Sound.Devices(output: true),
            "No speakers or headset found. Check the plug.");
        Devices(MicList, demo ? [new("c", "Headset microphone (USB)", true)] : Sound.Devices(output: false),
            "No microphone found.");
    }

    private void Devices(Panel list, List<SoundDevice> devices, string none)
    {
        list.Children.Clear();
        if (devices.Count == 0)
        {
            var t = new TextBlock { Text = none, FontSize = 14, Margin = new Thickness(4, 0, 0, 4), TextWrapping = TextWrapping.Wrap };
            t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            list.Children.Add(t);
            return;
        }
        foreach (var d in devices)
        {
            var b = Item(d.Name, null, d.IsDefault ? "\uE73E" : "\uE7F5", d.IsDefault, () =>
            {
                if (App.DemoScene is null && !Sound.MakeDefault(d.Id)) SoundNote.Text = "That didn't switch. Try again, or ask Mom or Dad.";
                FillSound();
            });
            b.Margin = new Thickness(0, 0, 0, 6);
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.Height = 42;
            list.Children.Add(b);
        }
    }

    private void VolumeMoved(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingVolume) return;
        if (App.DemoScene is null) { Sound.SetVolume((float)(VolumeSlider.Value / 100)); if (Sound.Muted && VolumeSlider.Value > 0) Sound.SetMuted(false); }
        ShowVolume(App.DemoScene is null && Sound.Muted);
    }

    private void ToggleMute(object s, RoutedEventArgs e)
    {
        if (App.DemoScene is null) Sound.SetMuted(!Sound.Muted);
        ShowVolume(App.DemoScene is null && Sound.Muted);
    }

    private void ShowVolume(bool muted)
    {
        VolumeText.Text = muted ? "Off" : $"{VolumeSlider.Value:0}";
        var glyph = muted || VolumeSlider.Value == 0 ? "\uE74F" : VolumeSlider.Value < 34 ? "\uE993" : VolumeSlider.Value < 67 ? "\uE994" : "\uE995";
        MuteGlyph.Text = SoundGlyph.Text = glyph;
        MuteButton.Tag = muted ? "on" : null;
    }

    /// <summary>Windows' own "Add a device" box (Bluetooth only), which works without Settings.</summary>
    private void PairDevice(object s, RoutedEventArgs e)
    {
        SoundPopup.IsOpen = false;
        if (App.DemoScene is not null) return;
        var wizard = System.IO.Path.Combine(Environment.SystemDirectory, "DevicePairingWizard.exe");
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(wizard) { UseShellExecute = false })?.Dispose(); }
        catch { HelpRequested?.Invoke(IntPtr.Zero); }   // not on this PC: at least he can ask for help
    }

    // ------------------------------------------------------------------ network

    /// <summary>Shows a red "No internet" or "Home server not answering" when that's why things aren't working.</summary>
    public void SetNetwork(bool hubReachable)
    {
        bool online;
        try { online = App.DemoScene is not null || System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable(); } catch { online = true; }
        var text = !online ? "No internet" : !hubReachable ? "Home server not answering" : "";
        NetText.Text = text;
        NetTrouble.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        NetTrouble.ToolTip = !online
            ? "This PC isn't connected. Check the network cable or Wi-Fi, or ask Mom or Dad."
            : "Your games still work and your time keeps counting down. Mom and Dad can't see requests until it's back.";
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
        try { OpenWindows.HideMinimised(); }
        catch { /* a minimised window just shows as a small title strip */ }
    }

    private void Refresh()
    {
        ClockText.Text = DateTime.Now.ToString("h:mm tt");
        if (_locked) { _stuckSite = null; StoresPopup.IsOpen = false; SoundPopup.IsOpen = false; if (IsVisible) Hide(); return; }
        // A game in full screen has the whole screen, as with Windows' own taskbar. He gets back with Alt+Tab,
        // or by leaving full screen. The bar hides for that rather than dropping out of "always on top": Windows
        // puts a window that stops being on top above every other window, so the bar (and the home screen it
        // belongs to) jumped over the game. World of Warcraft then looked like it never opened, and pressing it
        // on the bar minimised it (it was still "in front"), which brought the bar back on top, round and round.
        var full = false;
        if (App.DemoScene is null)
            try { full = OpenWindows.FullScreenInFront(); } catch { /* keep the bar up */ }
        if (full)
        {
            StoresPopup.IsOpen = false;
            SoundPopup.IsOpen = false;
            if (IsVisible) Hide();
        }
        else if (!IsVisible) Show();   // ShowActivated is off: coming back never takes the keyboard from his game
        Rebuild();   // also while hidden: a game frozen in full screen still brings up "Something stuck?"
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
            try { WatchForBlockedSites(open); } catch { /* only for the parents' Web page */ }
            try { WatchStuckSite(open, front); } catch { /* he can still ask in the chat */ }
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
            Programs.Children.Add(Item("Voice chat", null, "", voiceInFront, () =>
            {
                // Same as every other program button: brings it to the front, or puts it down when it is in front.
                if (App.DemoScene is null) OpenWindows.SwitchTo(voiceHandle, minimiseIfInFront: true);
                else voice.Activate();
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
