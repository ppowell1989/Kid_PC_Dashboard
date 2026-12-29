using System.Security.Principal;
using System.Text.RegularExpressions;
using KidsPc.Shared;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// Marvel Rivals' launcher needs administrator rights on the kid's own account. Without them it refuses to start the game:
/// "Game files cannot be restored at this time" (both PCs, 2026-12-22).
///
/// Letting Windows ask doesn't work well: Steam starts the launcher, the box has to be closed, and Steam and Windows then
/// both say the start failed ("Restrictions", Adam's PC, 2026-12-23), even when a parent allowed it for good and the game
/// opens a moment later. So this sets the launcher to "RunAsInvoker" in his registry: Steam's start goes through without
/// a question, and <see cref="AdminRequests"/> closes that copy and starts the launcher again with the rights a parent
/// allowed. His registry is only there while he is signed in.
/// </summary>
public sealed partial class AskForAdmin(DeviceConfig cfg, GameLibrary library, ILogger<AskForAdmin> log)
{
    private const string LayersKey = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    private const string Launcher = "MarvelRivals_Launcher", AppId = "2767030", Layer = "RunAsInvoker";

    private DateTimeOffset _checkedAt;
    private string? _sid;

    /// <summary>The process name to look for, and whether a program really is that launcher in a Steam library.</summary>
    public const string ProcessName = Launcher;
    public static bool IsLauncher(string exe) => InSteam().IsMatch(exe);
    [GeneratedRegex(@"^[a-z]:\\([^\\]+\\)*steamapps\\common\\[^\\]+\\MarvelRivals_Launcher\.exe$", RegexOptions.IgnoreCase)] private static partial Regex InSteam();

    /// <summary>Called on every round of the helper's loop; looks once a minute.</summary>
    public void Tick()
    {
        if (DateTimeOffset.Now - _checkedAt < TimeSpan.FromMinutes(1)) return;
        _checkedAt = DateTimeOffset.Now;
        try
        {
            using var hive = KidHive(writable: true);
            if (hive is null) return;
            foreach (var exe in Launchers())
            {
                using var k = hive.CreateSubKey(LayersKey, writable: true);
                var now = k.GetValue(exe) as string ?? "";
                if (now.Contains(Layer, StringComparison.OrdinalIgnoreCase)) continue;
                // Other compatibility settings on it stay; "run as administrator" would bring the question back. "~" only introduces the list.
                var keep = now.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t != "~" && !t.Equals("RUNASADMIN", StringComparison.OrdinalIgnoreCase));
                k.SetValue(exe, string.Join(' ', new[] { "~" }.Concat(keep).Append(Layer)), RegistryValueKind.String);
                log.LogInformation("{Exe} starts without Windows' question from now on", exe);
            }
        }
        catch (Exception ex) { log.LogWarning("could not set the game to start without Windows' question: {Msg}", ex.Message); }
    }

    /// <summary>For "Check the PC": compatibility settings on the launcher in his registry. RunAsInvoker is right.</summary>
    public object Report()
    {
        using var hive = KidHive(writable: false);
        using var k = hive?.OpenSubKey(LayersKey);
        return Launchers().Select(exe => new { exe, kid = k?.GetValue(exe) as string }).ToArray();
    }

    private List<string> Launchers() =>
        library.SteamInstalls().Where(i => i.Value.AppId == AppId).Select(i => Path.Combine(i.Key, Launcher + ".exe")).Where(File.Exists).ToList();

    private RegistryKey? KidHive(bool writable)
    {
        _sid ??= ((SecurityIdentifier)new NTAccount(cfg.KidUser).Translate(typeof(SecurityIdentifier))).Value;
        return Registry.Users.OpenSubKey(_sid, writable);
    }
}
