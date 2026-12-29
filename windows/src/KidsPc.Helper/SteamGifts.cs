using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// Steam gifts. A gift is accepted on store.steampowered.com/gifts, which <see cref="SteamLock"/> keeps shut, so the kid
/// got a gift window with nothing in it (both PCs, 2026-12-25). Steam opens that window by itself when a gift arrives and
/// at every start while one waits, and writes so in its webhelper log. That line becomes the event steam_gift, which the
/// hub turns into a question on the parents' phones. Their yes opens the store for a while (Lockdown.SteamStoreUntil);
/// then Steam is restarted once, when no game is running, so its gift window comes up again and loads.
/// </summary>
public sealed class SteamGifts(DeviceConfig cfg, EventQueue events, GameDeployer deployer, ILogger<SteamGifts> log)
{
    // [2026-12-26 09:29:25] CreatingView 1 browser:65536 popup:196610 url:https://store.steampowered.com/gifts
    private static readonly Regex GiftWindow = new(@"^\[(?<at>[\d-]{10} [\d:]{8})\] CreatingView .*url:https://store\.steampowered\.com/gifts\b",
        RegexOptions.Multiline | RegexOptions.Compiled);
    private const int TailBytes = 512 * 1024;

    private DateTime _seen = DateTime.Now.AddMinutes(-10);   // a gift window from before the helper started still counts, not last week's
    private DateTime _logChanged;
    private DateTimeOffset? _shownFor;                       // the opening Steam was already restarted for

    private string SteamLog => Path.Combine(cfg.SteamPath, "logs", "webhelper.txt");

    public void Tick(Lockdown? lockdown, bool kidHere, bool gameRunning)
    {
        try
        {
            if (LatestGiftWindow() is { } at && at > _seen)
            {
                _seen = at;
                if (!(lockdown?.StoreOpenNow ?? false))
                {
                    events.Add("steam_gift", "");
                    log.LogInformation("Steam has a gift for him; asking the parents to open its page");
                }
            }
            if (lockdown?.SteamStoreUntil is { } until && until > DateTimeOffset.Now && _shownFor != until && kidHere && !gameRunning)
            {
                _shownFor = until;
                deployer.AddNudge("steam_gift");
                log.LogInformation("store open until {Until} for a gift; asked the shell to restart Steam", until);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.LogDebug("Steam's log: {Msg}", ex.Message); }
    }

    /// <summary>When Steam last opened its gift window, or null when its log hasn't changed since the last look or has none.</summary>
    private DateTime? LatestGiftWindow()
    {
        var file = new FileInfo(SteamLog);
        if (!file.Exists || file.LastWriteTimeUtc == _logChanged) return null;
        using var s = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        s.Seek(-Math.Min(s.Length, TailBytes), SeekOrigin.End);
        using var r = new StreamReader(s, Encoding.UTF8);
        var last = GiftWindow.Matches(r.ReadToEnd()).LastOrDefault();
        _logChanged = file.LastWriteTimeUtc;
        return last is not null && DateTime.TryParseExact(last.Groups["at"].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
    }
}
