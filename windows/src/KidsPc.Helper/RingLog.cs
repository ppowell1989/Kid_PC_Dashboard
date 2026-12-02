namespace KidsPc.Helper;

/// <summary>The helper's last few hundred log lines, kept in memory so a parent's "Check the PC" report (see
/// <see cref="Diagnostics"/>) can carry them to the hub. The Windows event log still gets everything as before.</summary>
public sealed class RingLog : ILoggerProvider
{
    public static readonly RingLog Instance = new();
    private const int Keep = 300;
    private readonly Queue<string> _lines = new();
    private readonly object _gate = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName.Split('.').Last());

    public List<string> Lines()
    {
        lock (_gate) return [.. _lines];
    }

    private void Add(string line)
    {
        lock (_gate)
        {
            _lines.Enqueue(line.Length > 400 ? line[..400] : line);
            while (_lines.Count > Keep) _lines.Dequeue();
        }
    }

    public void Dispose() { }

    private sealed class Logger(RingLog ring, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var msg = formatter(state, exception);
            if (exception is not null) msg += $" ({exception.GetType().Name}: {exception.Message})";
            ring.Add($"{DateTimeOffset.Now:MM-dd HH:mm:ss} {logLevel.ToString()[..4]} {category}: {msg}");
        }
    }
}
