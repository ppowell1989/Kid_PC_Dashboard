namespace KidsPc.Shared;

/// <summary>
/// Where the Epic Games Launcher keeps itself and its records on a PC, used by both the helper (installs, what is
/// running) and the shell (starting games). Games are named by their Epic "app name" (Fortnite, Sugar for Rocket
/// League), which is what the launcher's own links and its install records use.
///
/// GUESS where marked: these come from how the launcher has behaved for years (and what tools like Playnite and
/// Legendary read), not from anything Epic documents.
/// </summary>
public static class Epic
{
    private static readonly string Pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static readonly string Pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    private static readonly string CommonData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

    /// <summary>Where the regular (v1) launcher may live. Its installer puts it in C:\Program Files\Epic Games\Launcher
    /// (seen on CI, launcher 1.3.210); older ones used Program Files (x86). Nothing in these folders is a game.</summary>
    public static readonly string[] LauncherFolders = [Path.Combine(Pf, "Epic Games", "Launcher"), Path.Combine(Pf86, "Epic Games", "Launcher")];

    /// <summary>Folders beside the games that Epic's installer fills with its own tools (never a game).</summary>
    public static readonly string[] ToolFolders = ["Launcher", "DirectXRedist", "Epic Online Services"];

    /// <summary>Download for Epic's new launcher (from launcher.epicgames.com, 2026-12-18). It installs per account.</summary>
    public const string NewSetupUrl = "https://launcher-public-service-prod06.ol.epicgames.com/launcher/api/installer/download/EpicGamesLauncherSetup-x86_64.exe";

    /// <summary>The kid's profile folder (C:\Users\adam). The shell runs as the kid, so its own profile is right; the
    /// helper runs as SYSTEM and sets this to the kid's before it looks.</summary>
    public static string Profile { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Epic's new launcher (v2, "EGL Preview", late 2026), which Patrick chose for the kids' PCs on 2026-12-18.
    /// It installs into the account's own folder, %LOCALAPPDATA%\Epic Games\Launcher, with the exe at the top (Playnite
    /// issue 4448), and replaces the regular one, which it removes when it can.</summary>
    public static string NewFolder => Path.Combine(Profile, "AppData", "Local", "Epic Games", "Launcher");

    public static string NewExe => Path.Combine(NewFolder, "EpicGamesLauncher.exe");

    public static bool NewInstalled => File.Exists(NewExe);

    /// <summary>The new launcher's data: installations.jsonl (its install records), auth\ (the signed-in account), cache\.</summary>
    public static string V2Data => Path.Combine(Profile, "AppData", "Local", "com.epicgames.eglv2");

    public static string V2Installs => Path.Combine(V2Data, "installations.jsonl");

    private static IEnumerable<string> Candidates() =>
        LauncherFolders.SelectMany(f => new[] { "Win64", "Win32" }.Select(arch => Path.Combine(f, "Portal", "Binaries", arch, "EpicGamesLauncher.exe")));

    /// <summary>The regular launcher's EpicGamesLauncher.exe, wherever this PC's installer put it.</summary>
    public static string LegacyExe => Candidates().FirstOrDefault(File.Exists) ?? Candidates().First();

    public static bool LegacyInstalled => Candidates().Any(File.Exists);

    /// <summary>The launcher to use: the new one when it is there, else the regular one.</summary>
    public static string LauncherExe => NewInstalled ? NewExe : LegacyExe;

    public static bool LauncherInstalled => NewInstalled || LegacyInstalled;

    /// <summary>A path inside either launcher's own folders.</summary>
    public static bool IsLauncherPath(string path) =>
        LauncherFolders.Append(NewFolder).Any(f => path.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    /// <summary>C:\ProgramData\Epic\EpicGamesLauncher\Data: install records and the account's library cache.</summary>
    public static string DataDir => Path.Combine(CommonData, "Epic", "EpicGamesLauncher", "Data");

    /// <summary>One .item file (JSON) per installed or installing game: AppName, DisplayName, InstallLocation, InstallSize,
    /// bIsIncompleteInstall. GUESS: an install that has only just started may sit in Manifests\Pending.</summary>
    public static string Manifests => Path.Combine(DataDir, "Manifests");

    /// <summary>Base64 of a JSON list of catalogue items: the games on the signed-in account (GUESS, as Playnite reads it).</summary>
    public static string CatalogCache => Path.Combine(DataDir, "Catalog", "catcache.bin");

    /// <summary>The launcher's list of finished installs: {"InstallationList":[{"InstallLocation","AppName",...}]}.</summary>
    public static string LauncherInstalledDat => Path.Combine(CommonData, "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat");

    /// <summary>Namespace and catalogue id of the games the hub offers by name, for when the launcher's library cache
    /// doesn't have them yet. From Legendary's metadata for each game (Fall Guys checked 2026-12-03).</summary>
    private static readonly Dictionary<string, (string Ns, string Item)> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Fortnite"] = ("fn", "4fe75bbc5a674f4f9b356b5c90567da5"),
        ["Sugar"] = ("9773aa1aa54f4f7b80e44bef04986cea", "530145df28a24424923f5828cc9031a1"),
        ["0a2d9f6403244d12969e11da6713137b"] = ("50118b7f954e450f8823df1614b24e80", "38ec4849ea4f4de6aa7b6fb0f2d278e1"),   // Fall Guys
    };

    private static (DateTime Stamp, Dictionary<string, (string Ns, string Item)> Map) _cache = (DateTime.MinValue, new());

    /// <summary>App name -> (namespace, catalogue id) for every game in the launcher's library cache (catcache.bin).</summary>
    private static Dictionary<string, (string Ns, string Item)> CachedIds()
    {
        try
        {
            var stamp = File.Exists(CatalogCache) ? File.GetLastWriteTimeUtc(CatalogCache) : DateTime.MinValue;
            if (stamp == _cache.Stamp) return _cache.Map;
            var map = new Dictionary<string, (string Ns, string Item)>(StringComparer.OrdinalIgnoreCase);
            if (stamp != DateTime.MinValue)
            {
                var json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(File.ReadAllText(CatalogCache).Trim()));
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var ns = item.TryGetProperty("namespace", out var n) ? n.GetString() ?? "" : "";
                    var id = item.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
                    if (!IsAppName(ns) || !IsAppName(id) || !item.TryGetProperty("releaseInfo", out var rel) || rel.ValueKind != System.Text.Json.JsonValueKind.Array) continue;
                    foreach (var ri in rel.EnumerateArray())
                        if (ri.TryGetProperty("appId", out var a) && a.GetString() is { Length: > 0 } app && IsAppName(app))
                            map.TryAdd(app, (ns, id));
                }
            }
            _cache = (stamp, map);
            return map;
        }
        catch { return _cache.Map; }
    }

    /// <summary>One install in the new launcher's records. The file is an append-only log: a header line, then one full
    /// record per change, the last one for an installationId winning, {"installationId", "deleted": true} removing it.
    /// artifactId is the app name the regular launcher used (Lbk launcher PR 349, Heroic PR 5981).</summary>
    public sealed record V2Install(string InstallationId, string AppName, string Namespace, string ItemId, string Dir, bool Complete, string LaunchExe);

    public static List<V2Install> V2Records()
    {
        var byId = new Dictionary<string, V2Install?>();
        try
        {
            if (!File.Exists(V2Installs)) return [];
            using var fs = new FileStream(V2Installs, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            while (sr.ReadLine() is { } line)
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    if (r.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                    string S(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() ?? "" : "";
                    var id = S("installationId");
                    if (id == "") continue;   // the header line
                    if (r.TryGetProperty("deleted", out var del) && del.ValueKind == System.Text.Json.JsonValueKind.True) { byId[id] = null; continue; }
                    if (S("parentInstallationId") != "") continue;   // add-ons
                    var complete = r.TryGetProperty("complete", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.True;
                    byId[id] = new(id, S("artifactId"), S("namespace"), S("itemId"), S("dir").Replace('/', '\\').TrimEnd('\\'), complete, S("launchExecutable"));
                }
                catch (System.Text.Json.JsonException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return byId.Values.Where(v => v is not null && v.AppName != "" && v.Dir != "").Select(v => v!).ToList();
    }

    /// <summary>Marks an install as gone in the new launcher's records (the same line it writes itself).</summary>
    public static void V2Forget(string installationId)
    {
        File.AppendAllText(V2Installs, System.Text.Json.JsonSerializer.Serialize(new { installationId, deleted = true }) + "\n");
    }

    private static Dictionary<string, (string Ns, string Item)> V2Ids()
    {
        var map = new Dictionary<string, (string Ns, string Item)>(StringComparer.OrdinalIgnoreCase);
        if (!NewInstalled) return map;   // the regular launcher uses plain app names
        foreach (var r in V2Records())
            if (IsAppName(r.Namespace) && IsAppName(r.ItemId)) map.TryAdd(r.AppName, (r.Namespace, r.ItemId));
        return map;
    }

    /// <summary>The new launcher keeps the signed-in account under com.epicgames.eglv2\auth (TcNo account switcher
    /// issue 552). GUESS: files there = signed in. Null when it can't tell.</summary>
    public static bool? V2SignedIn()
    {
        try
        {
            var auth = Path.Combine(V2Data, "auth");
            if (!Directory.Exists(V2Data)) return false;
            return Directory.Exists(auth) && Directory.EnumerateFiles(auth, "*", SearchOption.AllDirectories).Any();
        }
        catch { return null; }
    }

    /// <summary>The game's part of a launcher link. Epic's own desktop shortcuts name a game as namespace:catalogue
    /// id:app name, and that is the form its Install box answers to for games named by a 32-character id (Fall Guys
    /// opened only the launcher's home with its bare app name, on Adam's PC 2026-12-02). Bare name when unknown.</summary>
    private static string App(string appName)
    {
        var ids = CachedIds().TryGetValue(appName, out var c) ? c : V2Ids().TryGetValue(appName, out var v) ? v : Known.TryGetValue(appName, out var k) ? k : default;
        return ids.Ns is { Length: > 0 }
            ? $"{Uri.EscapeDataString(ids.Ns)}%3A{Uri.EscapeDataString(ids.Item)}%3A{Uri.EscapeDataString(appName)}"
            : Uri.EscapeDataString(appName);
    }

    /// <summary>Starts a game through the launcher, which stays in the background (silent=true).</summary>
    public static string LaunchUri(string appName) => $"com.epicgames.launcher://apps/{App(appName)}?action=launch&silent=true";

    /// <summary>Opens the launcher's Install box for a game on the account. GUESS: someone at the PC presses Install there.</summary>
    public static string InstallUri(string appName) => $"com.epicgames.launcher://apps/{App(appName)}?action=install";

    /// <summary>App names are letters, digits, and the odd dash or underscore (some are 32-character ids).</summary>
    public static bool IsAppName(string s) => s.Length is > 0 and <= 64 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
