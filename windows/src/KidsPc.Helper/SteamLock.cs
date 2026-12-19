using System.Runtime.InteropServices;
using System.Text;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// Keeps the Steam store and community pages shut on this PC, through Windows' hosts file: the names point nowhere, so
/// the Store and Community tabs in Steam (and the same pages in its in-game overlay) don't load. Steam's library,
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

    /// <summary>The store, checkout, community and support sites. GUESS: none of them is needed by the Steam app for
    /// the library, sign-in or downloads (those go to api.steampowered.com, login.steampowered.com and the content servers).</summary>
    public static readonly string[] Hosts =
    [
        "store.steampowered.com", "checkout.steampowered.com", "help.steampowered.com",
        "steamcommunity.com", "www.steamcommunity.com", "s.team",
    ];

    private static readonly string HostsFile = Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");
    private bool? _applied;
    private DateTimeOffset _checkedAt;

    public void Apply(Lockdown? lockdown)
    {
        var closed = !(lockdown?.SteamStore ?? false);
        if (_applied == closed && DateTimeOffset.Now - _checkedAt < TimeSpan.FromMinutes(5)) return;
        try
        {
            var text = File.Exists(HostsFile) ? File.ReadAllText(HostsFile) : "";
            var without = Strip(text);
            var want = closed ? without.TrimEnd('\r', '\n') + "\r\n\r\n" + Block() : without;
            if (want != text)
            {
                File.WriteAllText(HostsFile, want, new UTF8Encoding(false));
                FlushDns();
                log.LogInformation("Steam store {State} on this PC", closed ? "closed" : "open");
                if (_applied is not null) events.Add("steam_store", closed ? "closed" : "open");
            }
            _applied = closed;
            _checkedAt = DateTimeOffset.Now;
        }
        catch (Exception ex) { log.LogWarning("could not {Do} the Steam store: {Msg}", closed ? "close" : "open", ex.Message); }
    }

    private static string Block()
    {
        var sb = new StringBuilder(Begin).Append("\r\n");
        foreach (var h in Hosts) sb.Append("0.0.0.0 ").Append(h).Append("\r\n").Append(":: ").Append(h).Append("\r\n");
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
