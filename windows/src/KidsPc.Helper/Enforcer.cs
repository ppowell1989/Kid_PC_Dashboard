using System.Diagnostics;

namespace KidsPc.Helper;

/// <summary>
/// The hard edge of the time limit. The shell shows the lock screen; this makes sure games
/// actually stop, even if a game is running full-screen over the shell.
/// </summary>
public sealed class Enforcer(EventQueue events, AppControl apps, DefaultApps defaults, ILogger<Enforcer> log)
{
    private readonly HashSet<int> _logged = [];
    private readonly Dictionary<string, DateTimeOffset> _toolTold = new(StringComparer.OrdinalIgnoreCase);   // one report per tool per 10 minutes

    /// <param name="finishing">His time is up but these games may go on for now (Overtime.cs); null otherwise.</param>
    /// <param name="paused">A parent paused the PC: these games were open and stay open under the lock screen, and so does
    /// Chrome. Any other game is closed. Null when not paused.</param>
    public void Enforce(bool locked, Activity activity, IReadOnlyList<int>? finishing = null, IReadOnlyList<int>? paused = null)
    {
        defaults.Locked = locked;
        foreach (var p in activity.Processes)
        {
            // Edge: whatever it was opening goes to Chrome instead (usually already done the moment it started).
            if (p.Kind == "browser" && Path.GetFileName(p.Path).Equals("msedge.exe", StringComparison.OrdinalIgnoreCase))
            {
                defaults.Catch(p.Pid);
                continue;
            }
            var reason = locked && paused is null ? "time is up"
                : paused is not null && p.Approved is { } other && !paused.Contains(other.Id) ? "time is up"
                : finishing is not null && (p.Kind == "chrome" || p.Approved is { } g && !finishing.Contains(g.Id)) ? "time is up"
                : p.Kind is "steam" or "battlenet" or "epic" or "minecraft" && p.Approved is null ? "game not approved"
                : p.Kind == "browser" ? "only Chrome is allowed"
                : p.Kind == "tool" && !DesktopMode.AllowsTool(p.Path) ? "not for the kid's account"
                : p.Kind == "blocked" ? "not on the allow-list"
                : p.Kind == "curseforge" ? "only while a parent has it open"
                : null;
            if (reason is null) continue;
            Kill(p, reason);
        }
    }

    private void Kill(GameProcess p, string reason)
    {
        try
        {
            using var proc = Process.GetProcessById(p.Pid);
            proc.Kill(entireProcessTree: true);
            if (p.Kind == "curseforge") { log.LogInformation("closed CurseForge ({Reason})", reason); return; }   // its time is up: nothing he did
            if (p.Kind == "blocked") { apps.Tell(p.Path, "closed"); return; }
            if (p.Kind == "tool")
            {
                var name = Path.GetFileNameWithoutExtension(p.Path);
                if (_toolTold.TryGetValue(name, out var told) && DateTimeOffset.Now - told < TimeSpan.FromMinutes(10)) return;
                _toolTold[name] = DateTimeOffset.Now;
                log.LogInformation("closed {Path} ({Reason})", p.Path, reason);
                events.Add("tool_blocked", name);
                return;
            }
            if (_logged.Add(p.Pid))
            {
                log.LogInformation("stopped {Path} ({Reason})", p.Path, reason);
                var what = p.Approved?.Title ?? p.Name ?? (p.Kind == "chrome" ? "Chrome" : Path.GetFileNameWithoutExtension(p.Path));
                events.Add(reason switch { "time is up" => "stopped_time_up", "only Chrome is allowed" => "browser_blocked", _ => "game_blocked" }, what);
            }
        }
        catch (ArgumentException) { /* already exited */ }
        catch (Exception ex) { log.LogWarning("could not stop {Pid}: {Msg}", p.Pid, ex.Message); }
    }
}
