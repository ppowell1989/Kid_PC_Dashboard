using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// A parent's "Windows desktop for a while" on the kid's account: his next sign-in gets the ordinary Windows desktop
/// (explorer.exe) instead of the kid screen, for a set time, so a grown-up can do what only works there: sign the
/// Microsoft Store, the Xbox app and the Minecraft Launcher in to the Microsoft account that owns his games.
///
/// Why: Microsoft's own apps (Store, Xbox app) need explorer.exe running behind them. Under the kid screen they hang
/// and Windows closes them (Adam's and Barrett's PCs, 2026-12-18: WinStore.App "stopped interacting", the Xbox app
/// never showed), so the Minecraft licence ("Do you own this game or app?") could not be fixed from the kid screen.
///
/// Turning it on signs him out (his next sign-in starts the desktop); when it ends, or a parent ends it, he is signed out
/// again and the kid screen is back. While it's on, the helper doesn't close File Explorer, Settings or Control Panel.
/// The end time is kept on disk, so a helper restart doesn't cut it short or make it last forever.
/// </summary>
public static class DesktopMode
{
    private static readonly string FilePath = Path.Combine(DeviceConfig.Dir, "desktop-until.txt");
    private static readonly string[] Allowed = ["explorer.exe", "SystemSettings.exe", "control.exe"];

    public static DateTimeOffset? Until
    {
        get
        {
            try { return File.Exists(FilePath) && DateTimeOffset.TryParse(File.ReadAllText(FilePath).Trim(), out var t) ? t : null; }
            catch { return null; }
        }
    }

    public static bool On => Until is { } t && DateTimeOffset.Now < t;

    /// <summary>Whether this Windows tool may stay open in his session now.</summary>
    public static bool AllowsTool(string path) => On && Allowed.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);

    public static void Start(TimeSpan length)
    {
        Directory.CreateDirectory(DeviceConfig.Dir);
        File.WriteAllText(FilePath, DateTimeOffset.Now.Add(length).ToString("o"));
    }

    /// <summary>Ends it now. True when it was on (or its end time was still on disk).</summary>
    public static bool Stop()
    {
        try { if (!File.Exists(FilePath)) return false; File.Delete(FilePath); return true; }
        catch { return false; }
    }
}
