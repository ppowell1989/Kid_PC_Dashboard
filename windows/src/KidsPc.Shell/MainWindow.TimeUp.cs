using System.Windows;
using System.Windows.Interop;
using KidsPc.Shared;

namespace KidsPc.Shell;

/// <summary>
/// His time is running out: a card over the game at 10 minutes and again at 3, the same words on the home screen, and
/// "Finish my game", which keeps the game he is in open past his time until he leaves it, so a match is never cut off.
/// The helper does the keeping (Overtime.cs); this only shows it.
/// </summary>
public partial class MainWindow
{
    private const int LastWarning = 3;
    private const string DontStart = "Finish the match you're in, then close the game. Don't start a new one.";
    private static readonly TimeSpan CardStays = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Glance = TimeSpan.FromSeconds(6);   // cards that need no answer
    private int _warnedAt = int.MaxValue;   // the closest warning he has had: 10, then 3
    private (DateTimeOffset Until, int Stage) _graceTold;
    private bool _finishPressed;            // until the helper's next answer says so too

    private bool CanFinish => _state is { InGame: true, Finishing: false, Rules.FinishMinutes: > 0 } && !_finishPressed;

    private void ShowTimeWarning(Rules rules)
    {
        var t = rules.Time;
        if (_state!.Finishing) _finishPressed = false;
        if (_state.Locked) { TimeWarningCard.Hide(); WarningBanner.Visibility = Visibility.Collapsed; return; }
        if (_state.GraceUntil is { } until) ShowGrace(until, t.LockReason);
        else if (t.Warn)
        {
            var minutes = Minutes(t.MinutesLeft);
            var title = t.MinutesToBedtime <= t.MinutesLeft ? $"{minutes} until bedtime" : $"{minutes} left";
            var last = t.MinutesLeft <= LastWarning;
            var text = _state.Finishing ? "You can finish the match you're in. Don't start a new one." : last ? "Save your game now." : "Find a good place to save.";
            WarningText.Text = $"{title}. {text}";
            WarningBanner.Visibility = Visibility.Visible;
            var stage = last ? LastWarning : rules.WarningMinutes;
            if (stage < _warnedAt)
            {
                _warnedAt = stage;
                if (!_state.Finishing) ShowTimeCard(title, text, CardStays);   // he has answered: leave him to his match
            }
        }
        else
        {
            WarningBanner.Visibility = Visibility.Collapsed;
            _finishPressed = false;
            if (t.MinutesLeft > rules.WarningMinutes) _warnedAt = int.MaxValue;
        }
        FinishButton.Visibility = CanFinish ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string Minutes(int m) => $"{m} minute{(m == 1 ? "" : "s")}";

    /// <summary>His time is up and his game goes on: for a few minutes, or until he leaves it once he has pressed "Finish
    /// my game". Says so on the banner, on the bar, and in a card over the game.</summary>
    private void ShowGrace(DateTimeOffset until, string reason)
    {
        var left = until - DateTimeOffset.Now;
        var minutes = Math.Max(1, (int)Math.Ceiling(left.TotalMinutes));
        var finishing = _state!.Finishing || _finishPressed;
        var up = reason == "bedtime" ? "It's bedtime" : "Time's up";
        // Finishing: said once when his time runs out, and again when even that is nearly over.
        var stage = !finishing || minutes > 10 ? 0 : minutes > LastWarning ? 1 : 2;
        var title = stage == 0 ? up : $"{Minutes(minutes)} to finish";
        var text = stage > 0 ? "Then the game closes by itself. Save if you can." : finishing ? DontStart : $"Save now. The game closes at {until.LocalDateTime:h:mm tt}.";
        WarningText.Text = $"{title}. {text}";
        WarningBanner.Visibility = Visibility.Visible;
        _bar?.SetTime(finishing ? "Finish your match" : $"Closes in {minutes}m", "FuelEmpty", raw: true);
        if (_finishPressed && !_state.Finishing) return;   // the "stays open" card is up; the helper's new end comes in a moment
        if (_graceTold == (until, stage)) return;
        var answered = stage == 0 && _state.Finishing && _graceTold.Until != default && until > _graceTold.Until && _graceTold.Until > DateTimeOffset.Now;
        _graceTold = (until, stage);
        if (!answered) ShowTimeCard(title, text, CanFinish ? left : finishing ? Glance : CardStays);   // with the button it stays until he answers
    }

    /// <summary>Not IsActive: a click on a card makes that true for a moment although the game never left the front.</summary>
    private bool HomeInFront => OpenWindows.Foreground() == new WindowInteropHelper(this).Handle;

    /// <summary>The card over whatever he is in. On the home screen the banner already says it.</summary>
    private void ShowTimeCard(string title, string text, TimeSpan stay)
    {
        if (HomeInFront && App.DemoScene?.StartsWith("time-") != true) return;
        var offer = CanFinish;
        if (offer) text += " In a match? Click Finish my game or press F9, and it stays open until you're done.";
        TimeWarningCard.Show(this, title, text, offer ? "Finish my game" : null, offer ? () => _ = FinishGameAsync() : null, stay);
    }

    private async void PressFinish(object s, RoutedEventArgs e) => await FinishGameAsync();

    private async Task FinishGameAsync()
    {
        if (_finishPressed) return;
        _finishPressed = true;
        TimeWarningCard.Hide();
        FinishButton.Visibility = Visibility.Collapsed;
        string title, text;
        var ok = true;
        try
        {
            await _helper.GetAsync<object>(new PipeRequest("finish_game"));
            (title, text) = ("Your game stays open", DontStart);
        }
        catch (Exception ex)
        {
            _finishPressed = ok = false;
            (title, text) = ("That didn't work", Plain(ex));
        }
        StatusLine.Text = $"{title}. {text}";
        _statusHold = DateTimeOffset.Now.AddSeconds(10);
        if (!HomeInFront) TimeWarningCard.Show(this, title, text, null, null, ok ? TimeSpan.FromSeconds(3) : Glance, good: ok);
        await RefreshAsync();
    }

    /// <summary>While he is only finishing a game nothing else opens (the helper would close it again anyway).</summary>
    private bool MayStart(int? game)
    {
        if (_state?.GraceUntil is null || game is { } id && _state.GraceGames?.Contains(id) == true) return true;
        StatusLine.Text = "Your time is up. You can only finish the game you're in.";
        _statusHold = DateTimeOffset.Now.AddSeconds(10);
        return false;
    }
}
