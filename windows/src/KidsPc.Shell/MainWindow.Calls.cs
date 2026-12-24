using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Windows.Threading;
using KidsPc.Shared;

namespace KidsPc.Shell;

/// <summary>
/// Calling a friend or a brother, and being called. Each friend has Call and Message on the home screen
/// (MainWindow.Family.cs); the list here is everybody, for when they don't all fit there. The hub keeps who is ringing whom (hub/app/calls.py); this asks it for news every two seconds, shows
/// the ringing card, and opens the voice window once there is somebody to talk to or to wait for.
/// </summary>
public partial class MainWindow
{
    private readonly DispatcherTimer _callPoll = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly HashSet<long> _ringing = [];    // his own calls nobody has answered yet
    private CallNews? _calls;
    private long _cardFor, _handled;                 // the call the card is up for, and the last one he answered or turned down
    private bool _callBusy, _calling;
    private string _friendsSig = "";

    private void StartCalls()
    {
        if (App.DemoScene is not null) { _ = PollCallsAsync(); return; }   // who is around, once
        _callPoll.Tick += async (_, _) => await PollCallsAsync();
        _callPoll.Start();
    }

    private async Task PollCallsAsync()
    {
        if (_callBusy) return;
        _callBusy = true;
        try
        {
            _calls = await _helper.GetAsync<CallNews>(new PipeRequest("calls", Detail: _voiceRoomName));
            if (_calls is null) return;
            if (_state?.Rules is { } rules) BuildFamily(rules);   // a friend came or went
            foreach (var o in _calls.Outgoing.Where(o => o.State != "ringing" && _ringing.Remove(o.Id)))
                if (o.State != "answered")
                    _voice?.Ended(o.State == "declined" ? $"{o.Name} can't talk right now." : $"{o.Name} didn't answer. {o.Name} will see that you called.", last: _ringing.Count == 0);
            var c = _calls.Incoming;
            if (c is null || c.Id <= _handled)
            {
                if (_cardFor != 0) { _cardFor = 0; CallCard.Hide(); }   // they hung up, or it rang out
            }
            else if (_cardFor != c.Id)
            {
                _cardFor = c.Id;
                CallCard.Show(this, c.Name, _voice is null ? "is calling you" : "is calling too", () => _ = AnswerAsync(c), () => _ = DeclineAsync(c));
            }
            if (FriendsOverlay.Visibility == Visibility.Visible) BuildFriends();
        }
        catch { /* the home server is away: nothing can ring; the next round asks again */ }
        finally { _callBusy = false; }
    }

    private async Task AnswerAsync(IncomingCall c)
    {
        _handled = Math.Max(_handled, c.Id);
        _cardFor = 0;
        // From inside a game he stays in it: the voice window opens behind, and the bar's "Voice chat" button brings it up.
        var behind = !IsActive && _voice is not { IsActive: true };
        try { await _helper.GetAsync<CallStarted>(new PipeRequest("call_answer", Detail: c.Id.ToString())); }
        catch (Exception ex)   // they hung up in the same second
        {
            ChatToast.Show(this, c.Name, Plain(ex), OpenFriendsFromCard);
            return;
        }
        FriendsOverlay.Visibility = Visibility.Collapsed;
        await OpenVoiceAsync(c.Family, c.Id, behind: behind);
        if (behind && _voice is not null) ChatToast.Show(this, $"You're talking with {c.Name}", "Keep playing. To mute or leave, click here.", () =>
        {
            if (_voice is null) return;
            _voice.Topmost = true;      // up over the game once, like the home screen does
            _voice.Activate();
            _voice.Topmost = false;
        });
    }

    private async Task DeclineAsync(IncomingCall c)
    {
        _handled = Math.Max(_handled, c.Id);
        _cardFor = 0;
        try { await _helper.GetAsync<CallStarted>(new PipeRequest("call_decline", Detail: c.Id.ToString())); } catch { /* it rings out by itself */ }
    }

    /// <param name="to">A friend's chat id, or kid:&lt;id&gt; for a brother.</param>
    private async Task CallAsync(string to)
    {
        if (_calling) return;   // a double click is one call
        _calling = true;
        try
        {
            var c = await _helper.GetAsync<CallStarted>(new PipeRequest("call", Detail: to));
            if (c is null) return;
            var ringing = c.State == "ringing";
            if (ringing) _ringing.Add(c.Id);
            FriendsOverlay.Visibility = Visibility.Collapsed;
            await OpenVoiceAsync(to.StartsWith("kid:"), c.Id, ringing ? c.Name : "");
        }
        catch (Exception ex) { CallSays(Plain(ex)); }
        finally { _calling = false; }
    }

    /// <summary>He closed the voice window (or it couldn't open) while somebody was still being rung.</summary>
    private void HangUpRinging()
    {
        foreach (var id in _ringing.ToList()) _ = CancelAsync(id);
        _ringing.Clear();

        async Task CancelAsync(long id)
        {
            try { await _helper.GetAsync<CallStarted>(new PipeRequest("call_cancel", Detail: id.ToString())); } catch { /* it rings out by itself */ }
        }
    }

    private void CallSays(string text)
    {
        FriendsStatus.Text = text;
        FriendsStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        StatusLine.Text = text;
        _statusHold = DateTimeOffset.Now.AddSeconds(10);
    }

    // ------------------------------------------------------------------ who to call

    private void OpenFriends()
    {
        FriendsStatus.Visibility = Visibility.Collapsed;
        _friendsSig = "";
        BuildFriends();
        FriendsOverlay.Visibility = Visibility.Visible;
    }

    private void OpenFriendsFromCard() { BringToFront(); OpenFriends(); }

    private void CloseFriends(object s, RoutedEventArgs e) => FriendsOverlay.Visibility = Visibility.Collapsed;

    private void BuildFriends()
    {
        if (_state?.Rules is not { } rules) return;
        var friends = FriendsNow(rules);
        var brothers = rules.FamilyVoice ? rules.Family ?? [] : [];
        var sig = string.Join("|", friends.Select(f => $"{f.Id}:{f.Name}:{f.State}:{f.With}")) + "||" + string.Join("|", brothers.Select(b => $"{b.Id}:{b.Online}:{b.Locked}:{b.InFamilyVoice}:{b.Running}")) + _voiceRoom;
        if (sig == _friendsSig) return;
        _friendsSig = sig;
        FriendsList.Children.Clear();
        foreach (var f in friends)
        {
            var (words, green) = FriendWords(f);
            FriendsList.Children.Add(FriendRow(f.Name, words, green, f.State == "talking" ? "Join" : "Call", f.Id, f.Id));
        }
        foreach (var b in brothers)
        {
            var can = b.Online && !b.Locked;
            var words = !b.Online ? "PC is off" : b.Locked ? "Done for today" : b.InFamilyVoice ? "In family voice" : b.Running.Length > 0 && b.Running != "Chrome" ? $"Playing {b.Running}" : "On the PC now";
            FriendsList.Children.Add(FriendRow(b.Name, words, can, b.InFamilyVoice ? "Join" : "Call", can ? $"kid:{b.Id}" : "", "kids"));
        }
    }

    private List<FriendAround> FriendsNow(Rules rules) =>
        _calls?.Friends ?? rules.Friends.Select(f => new FriendAround(f.Code, f.FriendName, "")).ToList();

    /// <summary>What a friend is up to, and whether calling is likely to reach them.</summary>
    private static (string Words, bool Around) FriendWords(FriendAround f) => f.State switch
    {
        "here" => ("On the chat page now", true),
        "alerts" => ("Gets an alert when you call", true),
        "talking" => (f.With.Length > 0 ? $"Talking with {f.With}" : "In your call", true),
        "away" => ("Not around right now, but will see that you called", false),
        _ => ("", false),
    };

    private Border FriendRow(string name, string words, bool green, string call, string to, string conv)
    {
        var orb = new Grid { Width = 56, Height = 56, Margin = new Thickness(0, 0, 16, 0) };
        var circle = new Ellipse();
        circle.SetResourceReference(Shape.FillProperty, "AccentSoft");
        orb.Children.Add(circle);
        var initial = new TextBlock { Text = name[..1].ToUpperInvariant(), FontSize = 26, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        initial.SetResourceReference(TextBlock.FontFamilyProperty, "Display");
        initial.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        orb.Children.Add(initial);
        var dot = new Ellipse { Width = 17, Height = 17, StrokeThickness = 3, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
        dot.SetResourceReference(Shape.FillProperty, green ? "Good" : "Thumb");
        dot.SetResourceReference(Shape.StrokeProperty, "Well");
        orb.Children.Add(dot);

        var title = new TextBlock { Text = name, FontSize = 23, TextTrimming = TextTrimming.CharacterEllipsis };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "Display");
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var status = new TextBlock { Text = words, FontSize = 16, TextWrapping = TextWrapping.Wrap };
        status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { title, status } };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        if (_convs.Any(c => c.Id == conv))
            actions.Children.Add(ActionButton("Message", async () =>
            {
                FriendsOverlay.Visibility = Visibility.Collapsed;
                await OpenChatAsync(conv);
            }, quiet: true));
        var callButton = ActionButton(call, () => _ = CallAsync(to), enabled: to.Length > 0);
        actions.Children.Add(callButton);
        foreach (var b in actions.Children.OfType<Button>()) b.Margin = new Thickness(8, 0, 0, 0);

        DockPanel.SetDock(orb, Dock.Left);
        DockPanel.SetDock(actions, Dock.Right);
        var row = new Border { Padding = new Thickness(16, 13, 14, 13), Margin = new Thickness(0, 0, 0, 10), Child = new DockPanel { Children = { orb, actions, text } } };
        row.SetResourceReference(Border.BackgroundProperty, "Well");
        row.SetResourceReference(Border.CornerRadiusProperty, "RButton");
        return row;
    }

    // ------------------------------------------------------------------ the Call button at the top of a chat

    /// <summary>Who the Call button of a chat rings: that friend, or his brother. "" for a chat with more people in it.</summary>
    private string CallFor(ChatConv c) => c.Kind switch
    {
        "friend" => c.Id,
        "kids" when _state?.Rules is { FamilyVoice: true, Family: { Count: 1 } bro } => $"kid:{bro[0].Id}",
        _ => "",
    };

    private async void CallFromChat(object s, RoutedEventArgs e)
    {
        if (CallFor(CurrentConv) is not { Length: > 0 } to) return;
        await CallAsync(to);
        if (_voice is null && FriendsStatus.Text.Length > 0) ShowChatStatus(FriendsStatus.Text);   // "Barrett can't talk right now."
    }
}
