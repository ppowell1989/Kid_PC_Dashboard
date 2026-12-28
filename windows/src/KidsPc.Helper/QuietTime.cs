namespace KidsPc.Helper;

/// <summary>
/// When an update may sign the kid out. One look at which programs run is not enough: Fortnite, for one, has a
/// moment between its starter and the game itself with neither running, and an update that went in right then closed
/// it. So everything that says "he is busy" (a game running, a game or store just started, a voice call) is noted
/// here with its time, and an update waits until none of it has happened for a while.
/// Counts with the PC's uptime, not its clock, which gets corrected now and then.
/// </summary>
public sealed class QuietTime(Func<TimeSpan>? uptime = null)
{
    /// <summary>How long no game or call may have been open.</summary>
    public static readonly TimeSpan Needed = TimeSpan.FromMinutes(5);

    private readonly Func<TimeSpan> _uptime = uptime ?? (() => TimeSpan.FromMilliseconds(Environment.TickCount64));
    private readonly TimeSpan _since = (uptime ?? (() => TimeSpan.FromMilliseconds(Environment.TickCount64)))();
    private readonly object _gate = new();
    private TimeSpan? _busyAt;

    /// <summary>A game or a call is open, or he just started one.</summary>
    public void Busy() { lock (_gate) _busyAt = _uptime(); }

    /// <summary>Nothing for <see cref="Needed"/>. Until this service has watched for that long itself, it can't know.</summary>
    public bool ForAWhile { get { lock (_gate) return _uptime() - (_busyAt ?? _since) >= Needed; } }

    /// <summary>Nothing in the last <paramref name="span"/>, as far as this service saw: for the first minutes after his
    /// screen starts, when he hasn't begun anything yet and nothing is lost by signing him out.</summary>
    public bool During(TimeSpan span) { lock (_gate) return _busyAt is not { } at || _uptime() - at > span; }
}
