namespace KidsPc.Shared;

/// <summary>
/// What happens to the game he is in when his time runs out. It is never just closed under him: many online games punish
/// leaving a match (Patrick, 2026-12-27). Without a press it goes on for the few "grace" minutes. After "Finish my
/// game" it goes on until he leaves it, with a far limit so one press isn't a free evening. Only the games that were
/// running count.
/// A parent's pause closes nothing (Patrick, 2026-12-27): the kid screen covers his games and they are there again
/// after Resume. Only what was open when the pause came may stay.
/// The helper calls Tick on every look; it holds no clock of its own so the tests can run it.
/// </summary>
public sealed class Overtime
{
    /// <summary>A game may be gone this long (crashed, or its launcher handing over) before it counts as left.</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromSeconds(60);

    private bool _wasLocked = true;     // a PC that starts up locked has no game to finish
    private DateTimeOffset _seen, _last;
    private DateTimeOffset? _pausedAt;

    /// <summary>When his time ran out, while a game is going on after it; null otherwise.</summary>
    public DateTimeOffset? Since { get; private set; }
    public IReadOnlyList<int> Games { get; private set; } = [];

    /// <summary>While a parent has the PC paused: the games that were running when the pause came.</summary>
    public IReadOnlyList<int> Paused { get; private set; } = [];

    /// <summary>Until when the game may go on, or null when it may not (or his time isn't up).</summary>
    /// <param name="running">His approved games that are running now.</param>
    /// <param name="asked">He pressed "Finish my game".</param>
    public DateTimeOffset? Tick(bool locked, string reason, int[] running, bool asked, int graceMinutes, int finishMinutes, DateTimeOffset now)
    {
        var step = now - _last;
        _last = now;
        if (locked && reason == "paused")
        {
            if (_pausedAt is null) { _pausedAt = now; Paused = [.. running]; }
            if (Since is not null) { Since += step; _seen += step; }   // the minutes to finish a match wait too
            return null;
        }
        if (_pausedAt is { } at)
        {
            // His time can run out right as a parent resumes: his game then gets its last minutes like any other time.
            // Not when the pause simply ended at midnight, or a PC paused in the evening would wake up for them.
            if (now.AddMinutes(5).Date != at.Date) { _wasLocked = true; End(); }
            _pausedAt = null;
            Paused = [];
        }
        var justNow = locked && !_wasLocked;
        _wasLocked = locked;
        if (!locked) return End();
        if (justNow && running.Length > 0) { Since = _seen = now; Games = [.. running]; }
        if (Since is not { } since) return null;
        if (running.Any(Games.Contains)) _seen = now;
        else if (now - _seen > Gap) return End();
        var until = since.AddMinutes(asked ? Math.Max(graceMinutes, finishMinutes) : graceMinutes);
        return now < until ? until : End();
    }

    private DateTimeOffset? End() { Since = null; Games = []; return null; }
}
