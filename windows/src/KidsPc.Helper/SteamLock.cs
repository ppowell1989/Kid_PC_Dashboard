using System.Runtime.InteropServices;
using System.Text;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// Keeps the Steam store, and the community pages when the parents closed them, shut on this PC through Windows' hosts
/// file: the names point nowhere, so those tabs in Steam (and the same pages in its in-game overlay) don't load.
/// The two have their own switches because Steam adds friends on its community pages. Steam's library,
/// sign-in, downloads and games use other servers and keep working, so approved games still install by themselves.
/// Buying stays with the parents (the dashboard's Buy opens the store on their own phone or computer).
///
/// The kid can't edit the hosts file (administrators only). Programs that aren't Steam games can't be started from
/// Steam either ("Add a non-Steam game"): that is the app allow-list's job (AppControl.cs), and an unapproved Steam
/// game is closed when it starts (Enforcer.cs).
/// </summary>
public sealed class SteamLock(EventQueue events, ILogger<SteamLock> log)
{
    private const string Begin = "# Kids PC: Steam store closed (start). Changed by the Kids PC helper; edits here are put back.";
    private const string End = "# Kids PC: Steam store closed (end)";

    /// <summary>The store, checkout and support sites. GUESS: none of them is needed by the Steam app for
    /// the library, sign-in or downloads (those go to api.steampowered.com, login.steampowered.com and the content servers).</summary>
    public static readonly string[] StoreHosts =
        ["store.steampowered.com", "checkout.steampowered.com", "help.steampowered.com"];

    /// <summary>Profiles, adding friends, invite links (s.team), groups and forums.</summary>
    public static readonly string[] CommunityHosts =
        ["steamcommunity.com", "www.steamcommunity.com", "s.team"];

    private static readonly string HostsFile = Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");
    private (bool Store, bool Community)? _applied;
    private DateTimeOffset _checkedAt;

    public void Apply(Lockdown? lockdown)
    {
        var closed = (Store: !(lockdown?.StoreOpenNow ?? false), Community: !(lockdown?.SteamCommunity ?? false));
        if (_applied == closed && DateTimeOffset.Now - _checkedAt < TimeSpan.FromMinutes(5)) return;
        try
        {
            var text = File.Exists(HostsFile) ? File.ReadAllText(HostsFile) : "";
            var without = Strip(text);
            string[] hosts = [.. closed.Store ? StoreHosts : [], .. closed.Community ? CommunityHosts : []];
            var want = hosts.Length > 0 ? without.TrimEnd('\r', '\n') + "\r\n\r\n" + Block(hosts) : without;
            if (want != text)
            {
                File.WriteAllText(HostsFile, want, new UTF8Encoding(false));
                FlushDns();
                log.LogInformation("Steam store {Store}, community pages {Community} on this PC", Word(closed.Store), Word(closed.Community));
            }
            if (_applied is { } was)
            {
                if (was.Store != closed.Store) events.Add("steam_store", Word(closed.Store));
                if (was.Community != closed.Community) events.Add("steam_community", Word(closed.Community));
            }
            _applied = closed;
            _checkedAt = DateTimeOffset.Now;
        }
        catch (Exception ex) { log.LogWarning("could not change which Steam pages load: {Msg}", ex.Message); }
    }

    private static string Word(bool closed) => closed ? "closed" : "open";

    private static string Block(string[] hosts)
    {
        var sb = new StringBuilder(Begin).Append("\r\n");
        foreach (var h in hosts) sb.Append("0.0.0.0 ").Append(h).Append("\r\n").Append(":: ").Append(h).Append("\r\n");
        return sb.Append(End).Append("\r\n").ToString();
    }

    /// <summary>The hosts file without our block (and without blank lines left where it was).</summary>
    private static string Strip(string text)
    {
        var start = text.IndexOf(Begin, StringComparison.Ordinal);
        if (start < 0) return text;
        var end = text.IndexOf(End, start, StringComparison.Ordinal);
        var stop = end < 0 ? text.Length : end + End.Length;
        var rest = text[stop..].TrimStart('\r', '\n');
        var head = text[..start].TrimEnd('\r', '\n');
        return head.Length == 0 ? rest : rest.Length == 0 ? head + "\r\n" : head + "\r\n" + rest;
    }

    [DllImport("dnsapi.dll")] private static extern bool DnsFlushResolverCache();

    private static void FlushDns()
    {
        try { DnsFlushResolverCache(); } catch { /* the cache runs out by itself within a day */ }
    }
}
