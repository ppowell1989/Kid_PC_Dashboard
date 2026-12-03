using System.Windows;
using System.Windows.Controls;
using KidsPc.Shared;

namespace KidsPc.Shell;

/// <summary>
/// "+ Group" in the chat panel: he picks people from the list the hub gives him (his brothers and sisters, Mom and
/// Dad, his own approved friends, family members with a link) and asks. Nothing is made until Mom or Dad says OK
/// in Requests; then the group shows up as one more chat pill.
/// </summary>
public partial class MainWindow
{
    private bool _askingGroup;
    private readonly HashSet<string> _askPicked = [];
    private TextBox? _askName;

    private bool CanAskGroup => _chatList?.GroupPeople is { Count: > 0 };

    private Button GroupAskPill()
    {
        var b = new Button { Content = "+ Group", Margin = new Thickness(0, 0, 8, 6), FontSize = 15, Padding = new Thickness(14, 6, 14, 7) };
        b.SetResourceReference(StyleProperty, "Pill");
        if (!_askingGroup)
        {
            b.SetResourceReference(BackgroundProperty, "Well");
            b.SetResourceReference(ForegroundProperty, "Text");
        }
        b.ToolTip = "Ask Mom or Dad for a group chat";
        b.Click += (_, _) => ShowGroupAsk();
        return b;
    }

    private void ShowGroupAsk(IEnumerable<string>? picked = null, string name = "")
    {
        _askingGroup = true;
        _askPicked.Clear();
        foreach (var r in picked ?? []) _askPicked.Add(r);
        ChatLog.Children.Clear();
        ChatStatus.Visibility = Visibility.Collapsed;
        ClosePicturePicker(this, new RoutedEventArgs());

        var head = new TextBlock { Text = "Ask for a group chat", FontSize = 20, Margin = new Thickness(0, 4, 0, 4) };
        head.SetResourceReference(TextBlock.FontFamilyProperty, "Display");
        ChatLog.Children.Add(head);
        ChatLog.Children.Add(Muted("Pick who you want in it. Mom or Dad says OK first, and they can read it like every chat."));

        ChatLog.Children.Add(Muted("Name (you can skip it)", new Thickness(0, 12, 0, 4)));
        _askName = new TextBox { Text = name, FontSize = 16, Height = 42, Padding = new Thickness(10, 0, 10, 0), MaxLength = 40, VerticalContentAlignment = VerticalAlignment.Center };
        ChatLog.Children.Add(_askName);

        ChatLog.Children.Add(Muted("Who's in it", new Thickness(0, 12, 0, 6)));
        var people = new WrapPanel();
        foreach (var p in _chatList?.GroupPeople ?? [])
        {
            var b = new Button { Content = p.Name, Margin = new Thickness(0, 0, 8, 8), FontSize = 15, Padding = new Thickness(14, 6, 14, 7), Tag = p.Ref };
            b.SetResourceReference(StyleProperty, "Pill");
            void Paint()
            {
                var on = _askPicked.Contains(p.Ref);
                if (on) { b.ClearValue(BackgroundProperty); b.ClearValue(ForegroundProperty); }   // the Pill style's own accent
                else { b.SetResourceReference(BackgroundProperty, "Well"); b.SetResourceReference(ForegroundProperty, "Text"); }
            }
            b.Click += (_, _) =>
            {
                if (!_askPicked.Remove(p.Ref)) _askPicked.Add(p.Ref);
                Paint();
            };
            Paint();
            people.Children.Add(b);
        }
        ChatLog.Children.Add(people);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var ask = new Button { Content = "Ask Mom or Dad", Padding = new Thickness(18, 8, 18, 9), FontSize = 16, Margin = new Thickness(0, 0, 10, 0) };
        ask.SetResourceReference(StyleProperty, "Pill");
        ask.Click += async (_, _) => await SendGroupAskAsync();
        var back = new Button { Content = "Back", Padding = new Thickness(18, 8, 18, 9), FontSize = 16 };
        back.SetResourceReference(StyleProperty, "Pill");
        back.SetResourceReference(BackgroundProperty, "Well");
        back.SetResourceReference(ForegroundProperty, "Text");
        back.Click += async (_, _) => await CloseGroupAskAsync();
        row.Children.Add(ask);
        row.Children.Add(back);
        ChatLog.Children.Add(row);

        // What he asked for lately, so he knows it went through and what the answer was.
        foreach (var a in _chatList?.GroupAsks ?? [])
        {
            var title = a.Name.Length > 0 ? a.Name : string.Join(", ", a.People ?? []);
            var said = a.State switch { "approved" => "Mom or Dad said yes", "declined" => "Mom or Dad said not now", _ => "Waiting for Mom or Dad" };
            ChatLog.Children.Add(Muted($"{said}: {title}", new Thickness(0, 10, 0, 0)));
        }

        _pillSig = "";
        BuildConvPills();
        UpdateComposer();
        ChatScroll.ScrollToHome();
    }

    private static TextBlock Muted(string text, Thickness? margin = null)
    {
        var t = new TextBlock { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = margin ?? new Thickness(0, 0, 0, 4) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return t;
    }

    private async Task SendGroupAskAsync()
    {
        if (_askPicked.Count == 0) { ShowChatStatus("Pick at least one person for the group."); return; }
        var order = (_chatList?.GroupPeople ?? []).Select(p => p.Ref).Where(_askPicked.Contains);
        try
        {
            await _helper.GetAsync<object>(new PipeRequest("chat_group_ask", Detail: string.Join("\n", order), Note: _askName?.Text.Trim() ?? ""));
        }
        catch (Exception ex)
        {
            ShowChatStatus($"Didn't ask. {Plain(ex)}");
            return;
        }
        await CloseGroupAskAsync();
        ShowChatStatus("Asked! The group shows up here when Mom or Dad says OK.");
        await PollConvsAsync();
    }

    private async Task CloseGroupAskAsync()
    {
        if (!_askingGroup) return;
        _askingGroup = false;
        _chatLast = 0;
        ChatLog.Children.Clear();
        _pillSig = "";
        BuildConvPills();
        UpdateComposer();
        await PollChatAsync();
    }
}
