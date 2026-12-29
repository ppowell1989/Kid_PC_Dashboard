using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace KidsPc.Shell;

/// <summary>
/// The card over Chrome when a website is kept shut: "Ask Mom or Dad", with room to say why. Chrome's own page for that
/// can't be changed without an extension from the Web Store, so the kid screen puts this card on top of it. It comes
/// up without taking the keyboard, and goes away when he leaves the page. The same card tells him when it's open.
/// </summary>
public sealed class SiteCard : Window
{
    private static SiteCard? _showing;
    private readonly StackPanel _box = new();
    private readonly DispatcherTimer _hide = new();
    private bool _staysWithPage;   // goes away when he leaves the blocked page

    private SiteCard()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        SetResourceReference(FontFamilyProperty, "Body");
        SetResourceReference(ForegroundProperty, "Text");
        var card = new Border { Width = 500, Margin = new Thickness(12), Padding = new Thickness(26, 22, 26, 24), BorderThickness = new Thickness(3), Child = _box };
        card.SetResourceReference(Border.BackgroundProperty, "Card");
        card.SetResourceReference(Border.BorderBrushProperty, "Accent");
        card.SetResourceReference(Border.CornerRadiusProperty, "RCard");
        Content = card;
        _hide.Tick += (_, _) => Close();
        Closed += (_, _) => { _hide.Stop(); if (_showing == this) _showing = null; };
        SizeChanged += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - ActualWidth) / 2;
            Top = area.Top + (area.Height - ActualHeight) / 2;
        };
    }

    /// <summary>True when this window is the card.</summary>
    public static bool Is(IntPtr window) => _showing is not null && window != IntPtr.Zero && new WindowInteropHelper(_showing).Handle == window;

    /// <summary>He left the blocked page: the card about it goes too.</summary>
    public static void LeftPage() { if (_showing is { _staysWithPage: true } c) c.Close(); }

    /// <summary>Takes the card away whatever it says (the PC locked).</summary>
    public static void Shut() => _showing?.Close();

    /// <summary>Offers to ask for the site. <paramref name="send"/> gets his reason and returns null when it went
    /// through, or a sentence saying why it didn't.</summary>
    public static void Ask(string site, Func<string, Task<string?>> send, Action noThanks)
    {
        var c = Fresh(staysWithPage: true);
        c.Words($"{site} isn't open yet", "Do you want to ask Mom or Dad for it?");
        c._box.Children.Add(c.Small("Why do you want it? (you can skip this)", new Thickness(0, 16, 0, 6)));
        var note = new TextBox { FontSize = 17, Height = 46, Padding = new Thickness(12, 0, 12, 0), MaxLength = 200, VerticalContentAlignment = VerticalAlignment.Center };
        c._box.Children.Add(note);
        var status = c.Small("", new Thickness(0, 10, 0, 0));
        status.Visibility = Visibility.Collapsed;
        Button? ask = null;
        async Task Go()
        {
            if (!ask!.IsEnabled) return;
            ask.IsEnabled = false;
            var problem = await send(note.Text.Trim());
            if (_showing != c) return;   // he left the page meanwhile
            if (problem is null) { Waiting(site); return; }
            status.Text = problem;
            status.Visibility = Visibility.Visible;
            ask.IsEnabled = true;
        }
        ask = c.Btn("Ask Mom or Dad", main: true, () => _ = Go());
        c.Row(ask, c.Btn("No thanks", main: false, () => { c.Close(); noThanks(); }));
        c._box.Children.Add(status);
        note.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; _ = Go(); } };
        c.Show();
    }

    /// <summary>He has asked and nobody has answered yet.</summary>
    public static void Waiting(string site)
    {
        var c = Fresh(staysWithPage: true);
        c.Words("Asked! Waiting for Mom or Dad", $"You'll see it here when {site} is open.");
        c.Row(c.Btn("OK", main: true, c.Close));
        c.HideAfter(8);
        c.Show();
    }

    /// <summary>A parent said yes.</summary>
    public static void Opened(string site, Action open)
    {
        var c = Fresh(staysWithPage: false);
        c.Words($"{site} is open now", "Mom or Dad said yes.");
        c.Row(c.Btn("Open it", main: true, () => { c.Close(); open(); }), c.Btn("Later", main: false, c.Close));
        c.HideAfter(60);
        c.Show();
    }

    private static SiteCard Fresh(bool staysWithPage)
    {
        _showing?.Close();
        return _showing = new SiteCard { _staysWithPage = staysWithPage };
    }

    private void HideAfter(int seconds) { _hide.Interval = TimeSpan.FromSeconds(seconds); _hide.Start(); }

    private void Words(string title, string text)
    {
        var t = new TextBlock { Text = title, FontSize = 25, TextWrapping = TextWrapping.Wrap };
        t.SetResourceReference(TextBlock.FontFamilyProperty, "Display");
        _box.Children.Add(t);
        _box.Children.Add(new TextBlock { Text = text, FontSize = 18, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
    }

    private TextBlock Small(string text, Thickness margin)
    {
        var t = new TextBlock { Text = text, FontSize = 15, TextWrapping = TextWrapping.Wrap, Margin = margin };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return t;
    }

    private Button Btn(string text, bool main, Action click)
    {
        var b = new Button { Content = text, FontSize = 18, Padding = new Thickness(22, 11, 22, 12), Margin = new Thickness(0, 0, 10, 0) };
        b.SetResourceReference(StyleProperty, "Pill");
        if (!main)
        {
            b.SetResourceReference(BackgroundProperty, "Well");
            b.SetResourceReference(ForegroundProperty, "Text");
        }
        b.Click += (_, _) => click();
        return b;
    }

    private void Row(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 18, 0, 0) };
        foreach (var b in buttons) row.Children.Add(b);
        _box.Children.Add(row);
    }
}
