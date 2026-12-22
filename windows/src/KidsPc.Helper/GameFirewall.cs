namespace KidsPc.Helper;

/// <summary>
/// Windows Firewall without its questions, and with the approved games let through. The firewall itself stays on.
///
/// The first time a game waits for incoming connections (joining a friend's game, local multiplayer), Windows shows
/// "Windows Firewall has blocked some features of this app". Allowing it takes an administrator, so on a kid's account
/// it asks for a parent's password, and Microsoft's documentation says that whatever a standard user answers, rules
/// that BLOCK the game are written. So:
///
/// 1. the question is switched off for every network type;
/// 2. each approved game's own programs get a rule that lets connections in, and lose the block rules an earlier
///    question left behind. The rule goes when the game is removed or no longer approved.
///
/// Connections a game makes itself (sign-in, matchmaking, downloads) are not something the firewall stops by default.
/// </summary>
public sealed class GameFirewall(GamePrograms programs, ILogger<GameFirewall> log)
{
    private const string Group = "Kids PC games";       // on every rule written here: only these are ever taken off again
    private const int Inbound = 1, Block = 0, Allow = 1, AllProfiles = 0x7FFFFFFF;
    private static readonly (int Id, string Name)[] Profiles = [(1, "domain"), (2, "private"), (4, "public")];

    private DateTimeOffset _checkedAt, _triedAt;
    private IReadOnlyList<string>? _done;

    /// <summary>Called on every round of the helper's loop. Acts when the games' programs changed, and once an hour in
    /// case something else changed the firewall.</summary>
    public void Tick()
    {
        if (!programs.Ready) return;
        var now = programs.Current;
        if (ReferenceEquals(_done, now) && DateTimeOffset.Now - _checkedAt < TimeSpan.FromHours(1)) return;
        if (DateTimeOffset.Now - _triedAt < TimeSpan.FromSeconds(30)) return;    // after a failure, not on every round
        _triedAt = _checkedAt = DateTimeOffset.Now;
        try
        {
            Apply(now);
            _done = now;
        }
        catch (Exception ex) { log.LogWarning("could not set the firewall for the games: {Msg}", ex.Message); }
    }

    private static dynamic Policy() =>
        Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2") ?? throw new InvalidOperationException("Windows Firewall API missing"))!;

    private void Apply(IReadOnlyList<string> exes)
    {
        dynamic policy = Policy();
        foreach (var (id, name) in Profiles)
        {
            if ((bool)policy.NotificationsDisabled[id]) continue;
            policy.NotificationsDisabled[id] = true;
            log.LogInformation("firewall: no more questions on {Profile} networks", name);
        }

        var want = exes.ToDictionary(RuleName, e => e, StringComparer.OrdinalIgnoreCase);
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remove = new List<string>();
        var games = exes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (dynamic r in policy.Rules)
        {
            var name = (string?)r.Name ?? "";
            if ((string?)r.Grouping == Group)
            {
                if (want.ContainsKey(name)) have.Add(name); else remove.Add(name);
                continue;
            }
            // Only the rules Windows' own question leaves behind ("TCP Query User{...}path"), never one a parent made.
            if ((int)r.Direction == Inbound && (int)r.Action == Block && FromQuestion(name)
                && (string?)r.ApplicationName is { } app && games.Contains(Environment.ExpandEnvironmentVariables(app)))
                remove.Add(name);
        }
        foreach (var name in remove)
        {
            policy.Rules.Remove(name);
            log.LogInformation("firewall: took off {Rule}", name);
        }
        foreach (var (name, exe) in want.Where(w => !have.Contains(w.Key)))
        {
            dynamic r = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule")!)!;
            r.Name = name;
            r.Description = "An approved game on this PC. Written by Kids PC, and removed when the game is.";
            r.ApplicationName = exe;
            r.Direction = Inbound;
            r.Action = Allow;
            r.Profiles = AllProfiles;
            r.Grouping = Group;
            r.Enabled = true;
            policy.Rules.Add(r);
            log.LogInformation("firewall: lets {Exe} through", exe);
        }
    }

    private static string RuleName(string exe) => $"Kids PC game: {exe}";

    private static bool FromQuestion(string name) =>
        name.StartsWith("TCP Query User{", StringComparison.OrdinalIgnoreCase) || name.StartsWith("UDP Query User{", StringComparison.OrdinalIgnoreCase);

    /// <summary>For "Check the PC": whether the firewall is on, asks, or stops outgoing connections, and every rule that
    /// blocks a program (which is what would break a game).</summary>
    public object Report()
    {
        dynamic policy = Policy();
        var profiles = Profiles.Select(p => new
        {
            network = p.Name,
            on = (bool)policy.FirewallEnabled[p.Id],
            asks = !(bool)policy.NotificationsDisabled[p.Id],
            outgoing_allowed = (int)policy.DefaultOutboundAction[p.Id] == Allow,
        }).ToList();
        var ours = 0;
        var blocks = new List<object>();
        foreach (dynamic r in policy.Rules)
        {
            if ((string?)r.Grouping == Group) ours++;
            else if ((bool)r.Enabled && (int)r.Action == Block && blocks.Count < 100)
                blocks.Add(new { name = (string?)r.Name, program = (string?)r.ApplicationName, incoming = (int)r.Direction == Inbound });
        }
        return new { profiles, game_rules = ours, blocks };
    }
}
