using System.Windows;
using System.Windows.Controls;
using KidsPc.Shared;

namespace KidsPc.Shell;

/// <summary>
/// "Ask for more time", on the home screen and on the time's-up screen. The button itself says what happened: sending,
/// asked and waiting, or didn't send. While an ask waits for Mom or Dad it can't be pressed again; it comes back
/// when they answer.
/// </summary>
public partial class MainWindow
{
    private bool _timeSending, _lockCanAsk;
    private int _timeAskMinutes;
    private long _timeAskAfterMessage;                                    // newest parent message when he asked
    private DateTimeOffset _timeAskedUntil = DateTimeOffset.MinValue;     // sent, but not on the hub's waiting list here yet
    private DateTimeOffset _timeFailedUntil = DateTimeOffset.MinValue;    // say "didn't send" until then

    /// <summary>An ask for time is with Mom or Dad. The hub's list reaches this PC some seconds after he asks, so his own
    /// press counts until it does, or until a parent's answer gets here first.</summary>
    private bool TimeAskWaiting(Rules rules)
    {
        if (rules.PendingRequests.Any(r => r.Kind == "time")) { _timeAskedUntil = DateTimeOffset.MinValue; return true; }
        if (NewestMessage() > _timeAskAfterMessage) _timeAskedUntil = DateTimeOffset.MinValue;
        return DateTimeOffset.Now < _timeAskedUntil;
    }

    private long NewestMessage() => _state?.Messages?.Select(m => (long)m.Id).DefaultIfEmpty(0).Max() ?? 0;

    private void ShowTimeAsk()
    {
        var rules = _state?.Rules;
        var waiting = rules is not null && TimeAskWaiting(rules);
        var busy = waiting || _timeSending;
        var failed = !busy && DateTimeOffset.Now < _timeFailedUntil;

        AskTimeText.Text = _timeSending ? "Sending..." : waiting ? "Asked! Waiting for Mom or Dad" : failed ? "Didn't send. Try again" : "Ask for more time";
        AskTimeIcon.Text = waiting ? "\uE73E" : "\uE916";   // a tick, or the clock
        AskTimeButton.IsHitTestVisible = AskTimeButton.Focusable = !busy;   // not IsEnabled: that greys out the words he should read
        AskTimeButton.SetResourceReference(BackgroundProperty, busy ? "AccentSoft" : "Card");
        AskTimeButton.SetResourceReference(BorderBrushProperty, busy ? "AccentLine" : "Line");

        LockAsk.Visibility = _lockCanAsk && !busy ? Visibility.Visible : Visibility.Collapsed;
        LockAsked.Visibility = _lockCanAsk && busy ? Visibility.Visible : Visibility.Collapsed;
        var minutes = rules?.PendingRequests.FirstOrDefault(r => r.Kind == "time")?.Detail ?? _timeAskMinutes.ToString();
        LockAskedText.Text = _timeSending ? "Sending..." : $"Asked for {minutes} more minutes";
        LockAskedIcon.Visibility = _timeSending ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void AskForTime(object s, RoutedEventArgs e)
    {
        if (_timeSending || _state?.Rules is not { } rules || TimeAskWaiting(rules)) return;
        var minutes = (string)((Button)s).Tag;
        _timeSending = true;
        _timeFailedUntil = DateTimeOffset.MinValue;
        LockStatus.Text = "";
        ShowTimeAsk();
        try
        {
            _timeAskMinutes = int.Parse(minutes);
            _timeAskAfterMessage = NewestMessage();
            await _helper.GetAsync<object>(new PipeRequest("request", Kind: "time", Detail: minutes));
            _timeAskedUntil = DateTimeOffset.Now.AddMinutes(1);
        }
        catch (Exception ex)
        {
            _timeFailedUntil = _statusHold = DateTimeOffset.Now.AddSeconds(10);
            StatusLine.Text = LockStatus.Text = $"Couldn't send. {Plain(ex)}";
        }
        finally { _timeSending = false; }
        Render();   // also the words on the time's-up screen
    }
}
