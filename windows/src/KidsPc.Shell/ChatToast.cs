using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace KidsPc.Shell;

/// <summary>
/// A small card in the top right corner when someone writes in a chat he isn't looking at: who and what, with a sound. It floats over a game without taking the keyboard away from
/// it, goes away by itself, and a click on it opens the chat. This is the kid screen's own card, not a Windows
/// notification (those are switched off for his account).
///
/// A parent's message (a sign-in code sent from the dashboard, say) uses the same card while a store window like Epic
/// is in front: it stays up until it is clicked, so the code can be read and typed into the store without the
/// home screen jumping over it.
/// </summary>
public sealed class ChatToast : Window
{
    private static ChatToast? _showing;
    private readonly bool _stay;
    private readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromSeconds(8) };

    private ChatToast(FrameworkElement look, string heading, string text, Action onClick, bool stay)
    {
        _stay = stay;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;      // never steals the keyboard from a game
        Focusable = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        Cursor = Cursors.Hand;

        Brush Paint(string key, Color fallback) => look.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);
        var who = new TextBlock { Text = heading, FontSize = 14, Foreground = Paint("Muted", Colors.DimGray) };
        var words = new TextBlock
        {
            Text = text.Length > 140 ? text[..140] + "…" : text, FontSize = 19, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0), Foreground = Paint("Text", Colors.Black),
        };
        if (look.TryFindResource("Body") is FontFamily body) who.FontFamily = words.FontFamily = body;
        Content = new Border
        {
            Width = 380, Margin = new Thickness(12), Padding = new Thickness(18, 14, 18, 16), CornerRadius = new CornerRadius(14),
            Background = Paint("Card", Colors.White), BorderBrush = Paint("Accent", Colors.SeaGreen), BorderThickness = new Thickness(3),
            Child = new StackPanel { Children = { who, words } },
        };

        MouseLeftButtonUp += (_, _) => { Close(); onClick(); };
        _hide.Tick += (_, _) => Close();
        if (stay) words.FontSize = 24;
        Closed += (_, _) => { _hide.Stop(); if (_showing == this) _showing = null; };
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - ActualWidth - 20;
            Top = area.Top + 20;
            if (!stay) _hide.Start();
        };
    }

    /// <summary>Takes down a card that waits for a click, once its message is gone (answered, or cleared on the home screen).</summary>
    public static void CloseStaying() { if (_showing is { _stay: true } card) card.Close(); }

    /// <summary>Shows the card (replacing one that is still up) and plays a sound. With <paramref name="stay"/> it
    /// stays until clicked instead of going away after 8 seconds.</summary>
    public static void Show(FrameworkElement look, string heading, string text, Action onClick, bool stay = false)
    {
        try
        {
            _showing?.Close();
            _showing = new ChatToast(look, heading, text, onClick, stay);
            _showing.Show();
            Chimes.Message();
        }
        catch { /* the badge on the Family chat button still shows it */ }
    }
}
