namespace KidsPc.Shared;

/// <summary>
/// The CurseForge app, which a parent uses to put add-ons into World of Warcraft. Its setup (checked 2026-12-21, version
/// 1.342.0) installs for one Windows account, into that account's own AppData, and has no choice for the whole PC.
/// </summary>
public static class CurseForge
{
    /// <summary>What CurseForge's own installer asks for the newest version: a small text file with the setup's address,
    /// version and checksum. (The often-quoted curseforge-latest-win64.exe is a version from 2023.)</summary>
    public const string LatestUrl = "https://electron-updates.overwolf.com/electron-updates/electron/cfiahnpaolfnlgaihhmobmnjdafknjnjdpdabpcm/latest.yml";

    /// <summary>The kid's profile folder. The kid screen runs as him, so there it is simply his own.</summary>
    public static string Profile { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string Folder => Path.Combine(Profile, "AppData", "Local", "Programs", "CurseForge");

    /// <summary>Where the app puts its own updates. Not used here: the helper brings it up to date (CurseForgeSetup).</summary>
    public static string UpdaterFolder => Path.Combine(Profile, "AppData", "Local", "curseforge-updater");

    public static string Exe => Path.Combine(Folder, "CurseForge.exe");

    public static bool Installed => File.Exists(Exe);

    /// <summary>Whether a program sits in CurseForge's folders. He can write to them, so anything running from there is
    /// closed unless a parent has CurseForge open, whatever it is called.</summary>
    public static bool Owns(string path) => new[] { Folder, UpdaterFolder }
        .Any(f => path.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
}
