using System.Security.AccessControl;
using System.Security.Principal;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// World of Warcraft add-ons. A parent presses "Open CurseForge" on the dashboard and the CurseForge app opens on the
/// kid's screen for half an hour, so the parent can add, update or remove add-ons there. The rest of the time it is closed
/// on sight (Enforcer): it is a shop window for other games' mods with adverts and an account sign-in, not something for
/// the kids to browse. Add-ons stay in the game when it closes.
///
/// Each press first puts the app on the PC, or brings it up to date (CurseForgeSetup); it opens by itself after that, and
/// the half hour starts then.
/// The end time is kept on disk, so a helper restart in between doesn't close it early or leave it open.
/// </summary>
public sealed class AddOns(DeviceConfig cfg, GameLibrary library, AppInstaller apps, GameDeployer deployer, ILogger<AddOns> log)
{
    private static readonly string FilePath = Path.Combine(DeviceConfig.Dir, "curseforge-until.txt");
    private static readonly TimeSpan InstallWait = TimeSpan.FromMinutes(20);

    private TimeSpan _length;                    // how long it stays open once it opens
    private DateTimeOffset? _openBy;             // asked for, waiting for the install: give up after this
    private volatile Task? _update;              // looking for a newer version of the one that is there

    /// <summary>A parent has it open now: it may run in the kid's session.</summary>
    public static bool Open
    {
        get
        {
            try { return File.Exists(FilePath) && DateTimeOffset.TryParse(File.ReadAllText(FilePath).Trim(), out var t) && DateTimeOffset.Now < t; }
            catch { return false; }
        }
    }

    public (bool Ok, string Result) Start(TimeSpan length, bool kidHere)
    {
        if (!kidHere) return (false, "the kid isn't signed in on the PC, so there's no screen to open CurseForge on");
        if (library.WarcraftFolders().Count == 0) return (false, "World of Warcraft isn't on this PC yet");
        _length = length;
        _openBy = DateTimeOffset.Now + InstallWait;
        CurseForge.Profile = library.KidProfile();
        if (!CurseForge.Installed)
        {
            apps.InstallNow("curseforge");
            return (true, "CurseForge is being put on the PC first; it opens by itself when that's done");
        }
        if (_update is null or { IsCompleted: true })
            _update = Task.Run(async () =>
            {
                if (await CurseForgeSetup.BringUpToDateAsync(cfg, log) is { Length: > 0 } why) log.LogWarning("CurseForge: {Why}", why);
            });
        return (true, $"CurseForge is opening on the screen for {length.TotalMinutes:0} minutes");
    }

    /// <summary>Ends it now. The next look at what is running closes the app.</summary>
    public bool Stop()
    {
        var was = Open || _openBy is not null;
        _openBy = null;
        try { File.Delete(FilePath); } catch (Exception ex) { log.LogWarning("could not end CurseForge's time: {Msg}", ex.Message); }
        return was;
    }

    /// <summary>Opens it once it is on the PC.</summary>
    public void Tick(bool kidHere)
    {
        if (_openBy is not { } by) return;
        if (DateTimeOffset.Now > by) { _openBy = null; log.LogWarning("CurseForge wasn't on the PC in time, so it wasn't opened"); return; }
        if (_update is { IsCompleted: false }) return;
        // "installed" is only said when its setup has finished, not when its program first appears.
        apps.Ensure(["curseforge"]);
        if (!kidHere || !CurseForge.Installed || apps.Status.GetValueOrDefault("curseforge")?.State != "installed") return;
        PrepareFolders();
        File.WriteAllText(FilePath, DateTimeOffset.Now.Add(_length).ToString("o"));
        _openBy = null;
        deployer.AddNudge("curseforge_start");
    }

    /// <summary>CurseForge runs as the kid, a standard account, and the game is in Program Files, so each installed WoW
    /// version's add-on folder is made here and opened to him: that folder only. Add-ons are text the game reads; a
    /// program put there is still refused (AppControl). A folder that is really a link to somewhere else is left alone,
    /// so it can't be used to open up another part of the PC.</summary>
    private void PrepareFolders()
    {
        var sid = (SecurityIdentifier)new NTAccount(cfg.KidUser).Translate(typeof(SecurityIdentifier));
        foreach (var game in library.WarcraftFolders())
            try
            {
                var face = Path.Combine(game, "Interface");
                var addons = Path.Combine(face, "AddOns");
                if (new[] { game, face, addons }.Any(IsLink)) { log.LogWarning("{Dir} is a link, so it was left alone", addons); continue; }
                var dir = Directory.CreateDirectory(addons);
                var acl = dir.GetAccessControl();
                acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Modify,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                dir.SetAccessControl(acl);
            }
            catch (Exception ex) { log.LogWarning("could not open the add-on folder in {Game}: {Msg}", game, ex.Message); }
    }

    private static bool IsLink(string path) =>
        Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    /// <summary>For the "Check the PC" report: the app, and the add-on folders in each WoW version.</summary>
    public object Report() => new
    {
        app = CurseForge.Installed ? System.Diagnostics.FileVersionInfo.GetVersionInfo(CurseForge.Exe).ProductVersion : "",
        open = Open,
        add_ons = library.WarcraftFolders().ToDictionary(g => Path.GetFileName(g), g =>
        {
            var dir = Path.Combine(g, "Interface", "AddOns");
            return Directory.Exists(dir) ? Directory.EnumerateDirectories(dir).Select(d => Path.GetFileName(d)!).Order().Take(100).ToList() : new List<string>();
        }),
    };
}
