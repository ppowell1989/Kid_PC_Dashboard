using System.Diagnostics;

namespace KidsPc.Helper;

/// <summary>
/// Notices each time Windows puts its administrator password box on the kid's screen (its program is consent.exe), and
/// remembers when, during which game, and which programs had just started. Windows doesn't say which program asked, so
/// those are the clue to what still needs handling. In "Check the PC" and the helper's log. Changes nothing.
/// </summary>
public sealed class AdminBoxes(ILogger<AdminBoxes> log)
{
    private sealed record Box(DateTimeOffset At, string Game, string[] JustStarted);

    private readonly List<Box> _boxes = [];
    private int _lastPid;

    public void Tick(string game)
    {
        var session = (int)Sessions.ConsoleSessionId;
        var asking = Process.GetProcessesByName("consent");
        try
        {
            if (asking.FirstOrDefault(p => p.SessionId == session) is not { } box || box.Id == _lastPid) return;
            _lastPid = box.Id;
            var seen = new Box(DateTimeOffset.Now, game, JustStarted(session));
            lock (_boxes) { _boxes.Add(seen); if (_boxes.Count > 20) _boxes.RemoveAt(0); }
            log.LogInformation("Windows asked for an administrator during {Game}; just started: {Programs}", game == "" ? "no game" : game, string.Join(", ", seen.JustStarted));
        }
        catch (Exception ex) { log.LogDebug("administrator box: {Msg}", ex.Message); }
        finally { foreach (var p in asking) p.Dispose(); }
    }

    private static string[] JustStarted(int session)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try { if (p.SessionId == session && DateTime.Now - p.StartTime < TimeSpan.FromMinutes(1)) names.Add(p.ProcessName); }
                catch { /* gone already, or Windows' own */ }
            }
        }
        return names.ToArray();
    }

    public object Report() { lock (_boxes) return _boxes.ToList(); }
}
