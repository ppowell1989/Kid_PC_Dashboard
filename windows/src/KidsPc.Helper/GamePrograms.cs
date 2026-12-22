using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// The programs that belong to the approved games on this PC: what <see cref="RunAsKid"/> and <see cref="GameFirewall"/>
/// work on. A game's folder can hold tens of thousands of files, so each is searched when the game first shows up
/// (approved and installed) and then once an hour, because a game's update can add a program. Never while he is playing.
/// </summary>
public sealed class GamePrograms(GameLibrary library, ILogger<GamePrograms> log)
{
    // Installers and anti-cheat setup that come with a game. They need the administrator they ask for: without one they
    // would fail, not work. The stores run them with their own background service.
    private static readonly string[] SetupFolders = ["_CommonRedist", "CommonRedist", "Redist", "Redistributables", "_Redist", "Prerequisites", "Installers", "DirectX",
        "EasyAntiCheat", "BattlEye", "AntiCheatExpert"];
    private static readonly string[] SetupNames = ["setup", "install", "vcredist", "vc_redist", "dxsetup", "dotnet", "redist", "prereq"];

    private static readonly EnumerationOptions Deep = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 6 };
    private static readonly TimeSpan LookAgain = TimeSpan.FromHours(1);

    private readonly Dictionary<int, (string Dir, DateTimeOffset At, string[] Exes)> _games = [];
    private volatile string[] _current = [];
    private DateTimeOffset _checkedAt;

    /// <summary>Full paths of every approved, installed game's own programs. A new list object only when something changed.</summary>
    public IReadOnlyList<string> Current => _current;

    public bool Ready { get; private set; }

    /// <summary>Called on every round of the helper's loop; looks for new or removed games once a minute.</summary>
    public void Tick(Rules? rules, bool gameRunning)
    {
        if (rules is null || DateTimeOffset.Now - _checkedAt < TimeSpan.FromMinutes(1)) return;
        _checkedAt = DateTimeOffset.Now;
        try
        {
            var folders = library.InstalledGameFolders(rules);
            foreach (var id in _games.Keys.Where(id => !folders.ContainsKey(id)).ToList()) _games.Remove(id);
            foreach (var (id, dir) in folders)
            {
                var known = _games.TryGetValue(id, out var g) && g.Dir.Equals(dir, StringComparison.OrdinalIgnoreCase);
                if (known && (gameRunning || DateTimeOffset.Now - g.At < LookAgain)) continue;
                _games[id] = (dir, DateTimeOffset.Now, Directory.EnumerateFiles(dir, "*.exe", Deep).Where(f => !IsSetup(dir, f)).ToArray());
            }
            var all = _games.Values.SelectMany(g => g.Exes).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            if (!all.SequenceEqual(_current)) _current = all;   // the same list object while nothing changed: readers compare it
            Ready = true;
        }
        catch (Exception ex) { log.LogWarning("could not list the games' programs: {Msg}", ex.Message); }
    }

    private static bool IsSetup(string gameDir, string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        if (name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) || SetupNames.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase))) return true;
        var parts = Path.GetRelativePath(gameDir, file).Split(Path.DirectorySeparatorChar);
        return parts[..^1].Any(p => SetupFolders.Contains(p, StringComparer.OrdinalIgnoreCase));
    }
}
