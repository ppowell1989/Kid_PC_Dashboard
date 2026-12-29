using KidsPc.Shared;

namespace KidsPc.Shell;

/// <summary>Asking for a website from Chrome: he lands on one that is kept shut, a card offers to ask Mom or Dad, and
/// another says when it's open (see <see cref="SiteCard"/>).</summary>
public partial class MainWindow
{
    private string? _stuckOn;                                                 // the blocked site in front of him now
    private readonly HashSet<string> _sitesAsked = [];                        // asked since he signed in, not open yet
    private readonly HashSet<string> _siteWaiting = [];                       // seen on the hub's waiting list
    private readonly Dictionary<string, DateTimeOffset> _siteNoThanks = [];   // don't offer again until then

    /// <summary>The Chrome window he looks at shows a page that didn't open (its site), or he moved on (null).</summary>
    private async void StuckOnSite(string? site)
    {
        _stuckOn = site;
        if (site is null) { SiteCard.LeftPage(); return; }
        if (_siteNoThanks.TryGetValue(site, out var until) && DateTimeOffset.Now < until) { SiteCard.LeftPage(); return; }
        SiteState? st;
        try { st = await _helper.GetAsync<SiteState>(new PipeRequest("site_state", Detail: site)); }
        catch { return; }   // helper restarting: Chrome's own page still says it's blocked
        if (_stuckOn != site || _state is not { Locked: false }) return;
        if (st is not { Blocked: true }) SiteCard.LeftPage();   // allowed, just not reachable
        else if (st.Asked || _sitesAsked.Contains(site)) { _sitesAsked.Add(site); SiteCard.Waiting(site); }
        else ShowSiteAsk(site);
    }

    private void ShowSiteAsk(string site) => SiteCard.Ask(site, async why =>
    {
        try
        {
            await _helper.GetAsync<object>(new PipeRequest("request", Kind: "site", Detail: site, Note: why));
            _sitesAsked.Add(site);
            return null;
        }
        catch (Exception ex) { return $"Couldn't ask. {Plain(ex)}"; }
    }, noThanks: () => _siteNoThanks[site] = DateTimeOffset.Now.AddMinutes(2));

    /// <summary>A website he asked for is on the list now: offer to open it. While the PC is locked it waits.</summary>
    private void TellOpenedSites(Rules rules)
    {
        if (_sitesAsked.Count == 0 || _state is not { Locked: false }) return;
        foreach (var r in rules.PendingRequests.Where(r => r.Kind == "site")) _siteWaiting.Add(r.Detail);
        foreach (var site in _sitesAsked.ToList())
        {
            if (!BlockedSites.IsBlocked(rules.Web, site))
            {
                _sitesAsked.Remove(site);
                _siteWaiting.Remove(site);
                SiteCard.Opened(site, () => Launcher.OpenLink("https://" + site));
            }
            // It was on the waiting list and isn't any more, but still shut: a no. He may ask again another time.
            else if (_siteWaiting.Contains(site) && rules.PendingRequests.All(r => r.Detail != site))
            {
                _sitesAsked.Remove(site);
                _siteWaiting.Remove(site);
            }
        }
    }
}
