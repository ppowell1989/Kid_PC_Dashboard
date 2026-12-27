using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace KidsPc.Shell;

/// <summary>
/// "10 minutes left": a card at the top of the screen, over a game too, with "Finish my game" when he is in one. It never
/// takes the keyboard or the mouse from the game. In a game that holds the mouse he presses F9 instead; that key is only
/// taken while the card is up with the button on it. A click anywhere else on the card puts it away.
/// </summary>
public sealed class TimeWarningCard : Window
{
    private static TimeWarningCard? _showing;
    private readonly DispatcherTimer _hide = new();
    private readonly DispatcherTimer _onTop = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _done;

    /// <summary>The card, while it is up: a controller can reach its button from the home screen.</summary>
    public static TimeWarningCard? Up => _showing is { IsVisible: true } ? _showing : null;

    private TimeWarningCard(FrameworkElement look, string title, string text, string? button, Action? act, TimeSpan stay, bool good)
    {
        var edge = good ? ("Good", Colors.SeaGreen) : ("FuelEmpty", Colors.Firebrick);
        Title = "Time warning";   // never shown; TimeCard.ps1 finds the card by it
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;

        Brush Paint(string key, Color fallback) => look.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);
        // Some themes have see-through cards: over a game this one must be solid.
        Brush Solid(Brush b) => b is SolidColorBrush { Color: var c } ? new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B)) : b;
        var body = look.TryFindResource("Body") as FontFamily ?? FontFamily;
        var display = look.TryFindResource("Display") as FontFamily ?? body;

        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Width = 480 };
        words.Children.Add(new TextBlock { Text = title, FontSize = 32, FontFamily = display, Foreground = Paint("Text", Colors.Black), TextWrapping = TextWrapping.Wrap });
        words.Children.Add(new TextBlock { Text = text, FontSize = 19, FontFamily = body, Foreground = Paint("Muted", Colors.DimGray), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock
        {
            Text = good ? "\uE73E" : "\uE916", FontFamily = look.TryFindResource("Icons") as FontFamily ?? new FontFamily("Segoe MDL2 Assets"), FontSize = 44,
            Foreground = Paint(edge.Item1, edge.Item2), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 20, 0),
        });
        row.Children.Add(words);
        if (button is not null && act is not null)
        {
            void Press(string how)
            {
                if (_done) return;
                _done = true;
                ShellLog.Write($"time card: Finish my game by {how}");
                Close();
                act();
            }
            var b = new Button { Content = button, FontSize = 21, Focusable = false, Cursor = System.Windows.Input.Cursors.Hand };
            if (look.TryFindResource("Pill") is Style pill) b.Style = pill;
            b.Padding = new Thickness(26, 13, 26, 14);
            b.Margin = new Thickness(0);
            // The press counts, not the release: a game that holds the mouse pulls it back to the middle in between, and
            // then a button never sees a click (Fortnite, 2026-12-27: the card stayed up after they clicked it).
            b.PreviewMouseLeftButtonDown += (_, e) => { e.Handled = true; Press("mouse"); };
            b.Click += (_, _) => Press("controller");
            var side = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20, 0, 0, 0) };
            side.Children.Add(b);
            side.Children.Add(new TextBlock { Text = "or press F9", FontSize = 19, FontFamily = display, Foreground = Paint("Text", Colors.Black), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) });
            row.Children.Add(side);
            SourceInitialized += (_, _) =>
            {
                var h = new WindowInteropHelper(this).Handle;
                HwndSource.FromHwnd(h)?.AddHook((IntPtr _, int msg, IntPtr _, IntPtr _, ref bool handled) =>
                {
                    if (msg != WM_HOTKEY) return IntPtr.Zero;
                    handled = true;
                    Press("F9");
                    return IntPtr.Zero;
                });
                RegisterHotKey(h, 1, MOD_NOREPEAT, VK_F9);
            };
            Closing += (_, _) => UnregisterHotKey(new WindowInteropHelper(this).Handle, 1);
        }

        Content = new Border
        {
            Margin = new Thickness(12), Padding = new Thickness(24, 18, 24, 18), CornerRadius = new CornerRadius(18),
            Background = Solid(Paint("Card", Colors.White)), BorderBrush = Paint(edge.Item1, edge.Item2), BorderThickness = new Thickness(4),
            Child = row,
        };

        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(h)?.AddHook((IntPtr _, int msg, IntPtr _, IntPtr _, ref bool handled) =>
            {
                if (msg != WM_MOUSEACTIVATE) return IntPtr.Zero;
                handled = true;
                return MA_NOACTIVATE;
            });
            SetWindowLongPtr(h, GWL_EXSTYLE, GetWindowLongPtr(h, GWL_EXSTYLE) | (nint)(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));   // a click leaves the game in front
        };
        // Some full-screen games put themselves on top of everything again: stay above them while the card is up.
        _onTop.Tick += (_, _) => SetWindowPos(new WindowInteropHelper(this).Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE);
        Cursor = System.Windows.Input.Cursors.Hand;
        MouseLeftButtonDown += (_, _) => { if (_done) return; _done = true; ShellLog.Write("time card: put away with a click"); Close(); };
        _hide.Interval = stay;
        _hide.Tick += (_, _) => Close();
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - ActualWidth) / 2;
            Top = area.Top + (CallCard.Up is { } call ? call.Top + call.ActualHeight : 24);   // under a ringing call
            _hide.Start();
            _onTop.Start();
        };
        Closed += (_, _) => { _hide.Stop(); _onTop.Stop(); if (_showing == this) _showing = null; };
    }

    /// <summary>Shows the card (replacing one that is still up) with a sound. No button: only the words.</summary>
    public static void Show(FrameworkElement look, string title, string text, string? button, Action? act, TimeSpan stay, bool good = false)
    {
        Hide();
        try
        {
            _showing = new TimeWarningCard(look, title, text, button, act, stay, good);
            _showing.Show();
            if (!good) Chimes.Time();
            ShellLog.Write($"time card over the game: {title}{(button is null ? "" : " (with the button)")}");   // "I never saw it": look here
        }
        catch (Exception ex) { ShellLog.Write($"the time card didn't show: {ex.Message}"); }
    }

    public new static void Hide() => _showing?.Close();

    private const int GWL_EXSTYLE = -20, WM_HOTKEY = 0x312, WM_MOUSEACTIVATE = 0x21;
    private static readonly IntPtr MA_NOACTIVATE = new(3);
    private const long WS_EX_NOACTIVATE = 0x8000000, WS_EX_TOOLWINDOW = 0x80;
    private const uint MOD_NOREPEAT = 0x4000, VK_F9 = 0x78;
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(IntPtr h, int i);     // the shell is 64-bit only
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(IntPtr h, int i, nint v);
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10;
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr h, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr h, int id);
}
