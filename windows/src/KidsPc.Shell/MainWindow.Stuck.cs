using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KidsPc.Shared;

namespace KidsPc.Shell;

/// <summary>
/// "Something stuck?": what the kid gets when a game freezes. Ctrl+Shift+Esc (seen by the shell even while a game is
/// frozen), the bar's Help button, or a game in front that stops responding for a while all bring the home screen to the
/// front with this panel: each open program with a Close button, and "Get help from Mom or Dad", which sends a picture
/// of his screen to family chat. Closing asks the program nicely first and ends it only if it won't go. Parents see each
/// close in the activity feed.
/// </summary>
public partial class MainWindow
{
    private BitmapSource? _stuckShot;

    private void StartStuck()
    {
        KeyGuard.StuckKeys += () => ShowStuck(IntPtr.Zero);
        if (_bar is null) return;
        _bar.HelpRequested += ShowStuck;
        _bar.CloseRequested += (h, title) => _ = CloseProgramAsync(h, title, StatusLine);
    }

    /// <param name="flagged">A window that stopped responding, marked on the list (zero: none).</param>
    private void ShowStuck(IntPtr flagged)
    {
        // The picture for "Get help" is taken now, before this panel covers what he was looking at.
        _stuckShot = App.DemoScene is null ? OpenWindows.Screenshot() : null;
        var frozen = flagged != IntPtr.Zero ? StuckRows().FirstOrDefault(w => w.Handle == flagged) : null;
        StuckTitle.Text = frozen is null ? "Something stuck?" : $"{frozen.Title} isn't responding";
        StuckSub.Text = frozen is null
            ? "Close a program that froze. Anything the game saved is safe."
            : "It may come back by itself. If it doesn't, close it here. Anything the game saved is safe.";
        StuckStatus.Text = "";
        HelpButton.IsEnabled = true;
        BuildStuckList(flagged);
        StuckOverlay.Visibility = Visibility.Visible;
        Topmost = true;   // above a frozen game, until he's done here
        if (App.DemoScene is null) OpenWindows.ForceToFront(new WindowInteropHelper(this).Handle);
        Activate();
    }

    private void CloseStuck(object s, RoutedEventArgs e)
    {
        StuckOverlay.Visibility = Visibility.Collapsed;
        _stuckShot = null;
        Topmost = LockOverlay.Visibility == Visibility.Visible;
    }

    private List<OpenWindow> StuckRows() => App.DemoScene is not null ? DemoStuck : OpenWindows.List();

    private static readonly List<OpenWindow> DemoStuck =
    [
        new((IntPtr)102, "Brawlhalla", "Brawlhalla", null, ""),
        new((IntPtr)103, "Building a rocket - Google Chrome", "chrome", null, ""),
        new((IntPtr)101, "Steam", "steamwebhelper", null, ""),
    ];

    private void BuildStuckList(IntPtr flagged)
    {
        StuckList.Children.Clear();
        var rows = StuckRows();
        if (rows.Count == 0)
        {
            StuckList.Children.Add(new TextBlock { Text = "Nothing else is open right now.", FontSize = 18, Margin = new Thickness(2, 0, 0, 8) });
            return;
        }
        foreach (var w in rows)
        {
            var hung = (App.DemoScene is not null && w.Handle == (IntPtr)102) || w.Handle == flagged || OpenWindows.IsHung(w.Handle);
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var close = new Button { Content = hung ? "Close it" : "Close", FontSize = 17, Padding = new Thickness(20, 9, 20, 10), Margin = new Thickness(14, 0, 0, 0) };
            close.SetResourceReference(StyleProperty, "Pill");
            if (!hung)
            {
                close.SetResourceReference(BackgroundProperty, "Card");
                close.SetResourceReference(ForegroundProperty, "Text");
                close.SetResourceReference(BorderBrushProperty, "Line");
            }
            var h = w.Handle;
            var title = w.Title;
            close.Click += async (_, _) =>
            {
                close.IsEnabled = false;
                close.Content = "Closing…";
                await CloseProgramAsync(h, title, StuckStatus);
                BuildStuckList(IntPtr.Zero);
            };
            DockPanel.SetDock(close, Dock.Right);
            row.Children.Add(close);

            FrameworkElement pic = w.Icon is not null
                ? new Image { Source = w.Icon, Width = 30, Height = 30 }
                : new TextBlock { Text = w.Glyph, FontSize = 24 };
            if (pic is TextBlock g) { g.SetResourceReference(TextBlock.FontFamilyProperty, "Icons"); g.SetResourceReference(TextBlock.ForegroundProperty, "Accent"); }
            pic.VerticalAlignment = VerticalAlignment.Center;
            pic.Margin = new Thickness(4, 0, 14, 0);
            DockPanel.SetDock(pic, Dock.Left);
            row.Children.Add(pic);

            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            words.Children.Add(new TextBlock { Text = title, FontSize = 19, TextTrimming = TextTrimming.CharacterEllipsis });
            if (hung)
            {
                var note = new TextBlock { Text = "Not responding", FontSize = 15 };
                note.SetResourceReference(TextBlock.ForegroundProperty, "Bad");
                words.Children.Add(note);
            }
            row.Children.Add(words);

            var card = new Border { Padding = new Thickness(12, 10, 12, 10), Child = row, Margin = new Thickness(0, 0, 0, 8) };
            card.SetResourceReference(Border.BackgroundProperty, "Well");
            card.SetResourceReference(Border.CornerRadiusProperty, "RButton");
            StuckList.Children.Add(card);
        }
    }

    /// <summary>Closes one of his programs and tells him (in <paramref name="say"/>) and his parents how it went.</summary>
    private async Task CloseProgramAsync(IntPtr h, string title, TextBlock say)
    {
        if (App.DemoScene is not null) { say.Text = $"{title} closed."; return; }
        var wasHung = OpenWindows.IsHung(h);
        say.Text = $"Closing {title}…";
        var how = await OpenWindows.CloseAsync(h);
        say.Text = how switch
        {
            OpenWindows.Closed.Gone => $"{title} closed.",
            OpenWindows.Closed.Ended => $"{title} wouldn't close, so it was stopped. You can start it again from My games.",
            _ => $"{title} wouldn't close. Press \"Get help from Mom or Dad\".",
        };
        var detail = title + (wasHung ? " (not responding)" : "") + how switch
        {
            OpenWindows.Closed.Ended => ", had to be stopped",
            OpenWindows.Closed.StillThere => ", but it would not close",
            _ => "",
        };
        try { await _helper.GetAsync<object>(new PipeRequest("app_closed", Detail: detail)); }
        catch { /* the helper is restarting; he already has his answer */ }
    }

    /// <summary>Sends Mom and Dad a picture of his screen in family chat, so they can see what's stuck.</summary>
    private async void AskForHelp(object s, RoutedEventArgs e)
    {
        HelpButton.IsEnabled = false;
        StuckStatus.Text = "Sending…";
        var name = _state?.Rules?.Kid.Name ?? "I";
        var words = $"{name} needs help with the PC.";
        try
        {
            if (_stuckShot is { } shot)
                await _helper.GetAsync<object>(new PipeRequest("chat_picture", Detail: Convert.ToBase64String(Shrink(shot)), Note: words, Ref: "family"));
            else
                await _helper.GetAsync<object>(new PipeRequest("chat_send", Detail: words, Ref: "family"));
            StuckStatus.Text = "Sent! Mom and Dad can see your screen in family chat. They'll answer in Chat.";
        }
        catch (Exception ex)
        {
            StuckStatus.Text = $"Couldn't send. {Plain(ex)}";
            HelpButton.IsEnabled = true;
        }
    }
}
