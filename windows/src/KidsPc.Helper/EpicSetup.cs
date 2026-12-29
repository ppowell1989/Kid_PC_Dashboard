using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KidsPc.Shared;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// Tells the Epic launcher that a game's Easy Anti-Cheat setup is done.
///
/// The launcher runs a game's setup step (EasyAntiCheat_EOS_Setup.exe install ID) with administrator rights before every
/// start until it has seen that step succeed, and writes that down per game. The helper installs Easy Anti-Cheat
/// itself, but the launcher doesn't know that: it asked again at each start of Fall Guys and Rocket League on both PCs
/// (2026-12-24). A parent's yes couldn't end it either, because the box has to be closed first, and the launcher takes that
/// for a failed setup ("LS-0019-IS-PQE1223") and doesn't start the game.
///
/// So once Easy Anti-Cheat's own list in the registry, which only an administrator can change, has the game, this
/// writes the launcher's note: LastPrereqSucceededSHA1Hash in the regular launcher's .item file, and
/// lastPrereqSucceededSha1Hash in the new launcher's record. Both name the setup step by its hash, so a new version of
/// it is run again.
/// </summary>
public static partial class EpicSetup
{
    public const string SetupExe = "EasyAntiCheat_EOS_Setup.exe";

    // Fortnite's id is a word (Epic's help page: "install prod-fn"), the other games' are 32 characters.
    [GeneratedRegex(@"^\s*install\s+(?<id>[0-9a-f]{32}|prod-fn)\s*$", RegexOptions.IgnoreCase)] private static partial Regex InstallArgs();

    /// <summary>The id a setup command is about, or null when the command is anything else.</summary>
    public static string? IdIn(string args) => InstallArgs().Match(args) is { Success: true } m ? m.Groups["id"].Value.ToLowerInvariant() : null;

    /// <summary>Whether Easy Anti-Cheat has this game on its list.</summary>
    public static bool Installed(string id)
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var k = hklm.OpenSubKey(@"SOFTWARE\EasyAntiCheat_EOS");
        return (k?.GetValue("ProductsInstalled") as string ?? "").Split(';').Contains(id, StringComparer.OrdinalIgnoreCase);
    }

    public static bool LauncherRunning()
    {
        var all = Process.GetProcessesByName("EpicGamesLauncher");
        foreach (var p in all) p.Dispose();
        return all.Length > 0;
    }

    /// <summary>Writes the note for one game. The launcher must be closed: it keeps these records in memory and would write
    /// the old ones back. True when the note is there now, or the game has no Easy Anti-Cheat step.</summary>
    public static bool MarkDone(EpicInstall rec)
    {
        if (rec.V2Id == "")
        {
            var text = File.ReadAllText(rec.File);
            var changed = MarkItem(text, StepOf(rec));
            if (changed is null) return false;
            if (changed != text) File.WriteAllText(rec.File, changed, new UTF8Encoding(false));
            return true;
        }
        string? last = null;
        foreach (var line in File.ReadLines(rec.File).Where(l => l.Contains(rec.V2Id, StringComparison.Ordinal))) last = line;
        if (last is null) return false;
        var now = MarkRecord(last, DateTimeOffset.UtcNow);
        if (now is null) return false;
        if (now != last)
        {
            using var fs = new FileStream(rec.File, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var newline = true;
            if (fs.Length > 0) { fs.Seek(-1, SeekOrigin.End); newline = fs.ReadByte() == '\n'; }
            fs.Seek(0, SeekOrigin.End);
            fs.Write(Encoding.UTF8.GetBytes((newline ? "" : "\n") + now + "\n"));
        }
        return true;
    }

    /// <summary>The .item file doesn't say what the step is, so the game's folder has to: its Easy Anti-Cheat setup and id.</summary>
    private static string? StepOf(EpicInstall rec)
    {
        var setup = SetupIn(rec.Folder);
        return setup is null ? null : IdFor(setup);
    }

    public static string? SetupIn(string folder) => Directory.EnumerateFiles(folder, SetupExe,
        new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 6 }).FirstOrDefault();

    /// <summary>The id from the Settings.json beside the setup. Fortnite has none there; its id is always the same.</summary>
    public static string? IdFor(string setup)
    {
        var settings = Path.Combine(Path.GetDirectoryName(setup)!, "Settings.json");
        if (!File.Exists(settings)) return setup.Contains(@"\FortniteGame\", StringComparison.OrdinalIgnoreCase) ? "prod-fn" : null;
        var id = Regex.Match(File.ReadAllText(settings), "\"productid\"\\s*:\\s*\"([A-Za-z0-9]+)\"", RegexOptions.IgnoreCase).Groups[1].Value;
        return id == "" ? null : id.ToLowerInvariant();
    }

    /// <summary>The .item text with the note in it. Unchanged when there is no step or it is noted already, null when it can't be.</summary>
    internal static string? MarkItem(string text, string? id)
    {
        var r = JsonNode.Parse(text) as JsonObject;
        var hash = (string?)r?["PrereqSHA1Hash"] ?? "";
        if (hash == "" || hash.Equals((string?)r!["LastPrereqSucceededSHA1Hash"], StringComparison.OrdinalIgnoreCase)) return text;
        if (id is null || !Installed(id)) return null;
        r["LastPrereqSucceededSHA1Hash"] = hash;
        return r.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>The same for a line of the new launcher's records, which does say what the step is.</summary>
    internal static string? MarkRecord(string line, DateTimeOffset now)
    {
        if (JsonNode.Parse(line) is not JsonObject r) return null;
        var hash = (string?)r["prereqSha1Hash"] ?? "";
        if (hash == "" || hash.Equals((string?)r["lastPrereqSucceededSha1Hash"], StringComparison.OrdinalIgnoreCase)) return line;
        var path = ((string?)r["prereqPath"] ?? "").Replace('/', '\\');
        if (!Path.GetFileName(path).Equals(SetupExe, StringComparison.OrdinalIgnoreCase)) return null;
        if (IdIn((string?)r["prereqArgs"] ?? "") is not { } id || !Installed(id)) return null;
        r["lastPrereqSucceededSha1Hash"] = hash;
        r.Remove("lastPrereqFailure");
        r["writtenAt"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
        return r.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
}
