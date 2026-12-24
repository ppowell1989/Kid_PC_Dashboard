using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace KidsPc.Shell;

/// <summary>
/// "Max is calling": a ringing card at the top of the screen, over a game too, with Answer and Not now. It never takes
/// the keyboard or the mouse from the game. In a game that holds the mouse he presses F8 to answer; that key is only
/// taken while the card is up.
/// </summary>
public sealed class CallCard : Window
{
    private static CallCard? _showing;
    private bool _done;

    /// <summary>The card, while someone is ringing: a controller can reach its buttons from the home screen.</summary>
    public static CallCard? Up => _showing is { IsVisible: true } ? _showing : null;

    private CallCard(FrameworkElement look, string name, string what, Action answer, Action decline)
    {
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
        // Some themes have see-through cards and light greens: over a game the card must be solid, and its Answer readable.
        Brush Solid(Brush b) => b is SolidColorBrush { Color: var c } ? new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B)) : b;
        Brush ReadableOn(Brush b) => b is SolidColorBrush { Color: var c } && c.R * 0.299 + c.G * 0.587 + c.B * 0.114 > 150 ? new SolidColorBrush(Color.FromRgb(0x12, 0x16, 0x1F)) : Brushes.White;
        var good = Paint("Good", Colors.SeaGreen);
        var body = look.TryFindResource("Body") as FontFamily ?? FontFamily;
        var display = look.TryFindResource("Display") as FontFamily ?? body;
        TextBlock Words(string text, double size, Brush colour, FontFamily font) =>
            new() { Text = text, FontSize = size, Foreground = colour, FontFamily = font, TextTrimming = TextTrimming.CharacterEllipsis };

        var orb = new Grid { Width = 72, Height = 72, Margin = new Thickness(0, 0, 18, 0), VerticalAlignment = VerticalAlignment.Center };
        orb.Children.Add(new Ellipse { Fill = Paint("Accent", Colors.RoyalBlue) });
        var initial = Words(name[..1].ToUpperInvariant(), 34, Paint("OnAccent", Colors.White), display);
        initial.HorizontalAlignment = HorizontalAlignment.Center;
        initial.VerticalAlignment = VerticalAlignment.Center;
        orb.Children.Add(initial);

        Button Choice(string text, Brush back, Brush fore, Action act)
        {
            var b = new Button { Content = text, FontSize = 19, Padding = new Thickness(26, 13, 26, 14), Margin = new Thickness(10, 0, 0, 0), Focusable = false, Cursor = System.Windows.Input.Cursors.Hand };
            if (look.TryFindResource("Pill") is Style pill) b.Style = pill;
            b.Margin = new Thickness(10, 0, 0, 0);
            b.Background = back;
            b.Foreground = fore;
            b.Click += (_, _) => Done(act);
            return b;
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20, 0, 0, 0) };
        buttons.Children.Add(Choice("Not now", Paint("Well", Colors.WhiteSmoke), Paint("Text", Colors.Black), decline));
        buttons.Children.Add(Choice("Answer", good, ReadableOn(good), answer));

        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Width = 250 };
        words.Children.Add(Words(name, 27, Paint("Text", Colors.Black), display));
        words.Children.Add(Words(what, 17, Paint("Muted", Colors.DimGray), body));
        words.Children.Add(Words("Press F8 to answer", 15, Paint("Muted", Colors.DimGray), body));

        Content = new Border
        {
            Margin = new Thickness(12), Padding = new Thickness(22, 18, 22, 18), CornerRadius = new CornerRadius(18),
            Background = Solid(Paint("Card", Colors.White)), BorderBrush = good, BorderThickness = new Thickness(4),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { orb, words, buttons } },
        };

        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            SetWindowLongPtr(h, GWL_EXSTYLE, GetWindowLongPtr(h, GWL_EXSTYLE) | (nint)(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));   // a click on Answer leaves the game in front
            HwndSource.FromHwnd(h)?.AddHook((IntPtr _, int msg, IntPtr _, IntPtr _, ref bool handled) =>
            {
                if (msg != WM_HOTKEY) return IntPtr.Zero;
                handled = true;
                Done(answer);
                return IntPtr.Zero;
            });
            RegisterHotKey(h, 1, MOD_NOREPEAT, VK_F8);
        };
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - ActualWidth) / 2;
            Top = area.Top + 24;
        };
        Closing += (_, _) => UnregisterHotKey(new WindowInteropHelper(this).Handle, 1);
        Closed += (_, _) =>
        {
            if (_showing != this) return;
            _showing = null;
            Chimes.Ring(false);
        };
    }

    private void Done(Action act)
    {
        if (_done) return;
        _done = true;
        Close();
        act();
    }

    public static void Show(FrameworkElement look, string name, string what, Action answer, Action decline)
    {
        Hide();
        try
        {
            _showing = new CallCard(look, name, what, answer, decline);
            _showing.Show();
            Chimes.Ring(true);
        }
        catch (Exception ex) { ShellLog.Write($"the call card didn't show: {ex.Message}"); }
    }

    public new static void Hide() => _showing?.Close();

    private const int GWL_EXSTYLE = -20, WM_HOTKEY = 0x312;
    private const long WS_EX_NOACTIVATE = 0x8000000, WS_EX_TOOLWINDOW = 0x80;
    private const uint MOD_NOREPEAT = 0x4000, VK_F8 = 0x77;
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(IntPtr h, int i);     // the shell is 64-bit only
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(IntPtr h, int i, nint v);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr h, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr h, int id);
}
