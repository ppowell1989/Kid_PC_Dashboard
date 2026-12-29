using System.Text.RegularExpressions;

namespace KidsPc.Shared;

/// <summary>
/// Spots a website Chrome refused to open. Chrome keeps blocked pages out of its history, and telling us needs an
/// extension from the Web Store. But the window of a page that didn't open is titled with just the site's name
/// ("www.youtube.com - Google Chrome"), so the kid's screen reads that and the helper checks it against the rules.
/// Only the site is known, not the page, and only a tab he actually looks at.
/// </summary>
public static partial class BlockedSites
{
    [GeneratedRegex(@"^((?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+[a-z][a-z0-9-]*[a-z0-9]) - Google Chrome$", RegexOptions.IgnoreCase)]
    private static partial Regex BareSite();

    /// <summary>The site, when a Chrome window's title is nothing but a site's name. Null for a page that opened.</summary>
    public static string? SiteInTitle(string title) =>
        BareSite().Match(title) is { Success: true } m ? Bare(m.Groups[1].Value) : null;

    /// <summary>True when the rules keep this site shut. A site that is allowed but wasn't reachable isn't blocked.</summary>
    public static bool IsBlocked(WebRules web, string site)
    {
        site = Bare(site);
        var allowed = web.AllowedSites.Append("accounts.google.com").Any(rule => Covers(rule, site));
        if (allowed) return false;
        // Allow-list: everything else is shut. Open web: only the other search engines are.
        return web.Mode == "allowlist" || (web.Search?.Block ?? []).Any(rule => Covers(rule, site));
    }

    /// <summary>Chrome's own matching for the plain rules we write: "x.com" is x.com and everything under it. A rule for
    /// one part of a site ("epicgames.com/id") doesn't open or shut the rest of it.</summary>
    private static bool Covers(string rule, string site)
    {
        rule = rule.Trim();
        var scheme = rule.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) rule = rule[(scheme + 3)..];
        if (rule.TrimEnd('/').Contains('/')) return false;
        rule = Bare(rule.TrimEnd('/'));
        return rule.Length > 0 && (site == rule || site.EndsWith("." + rule, StringComparison.Ordinal));
    }

    private static string Bare(string host)
    {
        host = host.ToLowerInvariant();
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }
}
