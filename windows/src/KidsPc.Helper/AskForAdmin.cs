using System.Security.Principal;
using KidsPc.Shared;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// Lets Marvel Rivals' launcher ask for the administrator rights it needs, so the question reaches the parents' phones
/// (<see cref="AdminRequests"/>).
///
/// An earlier version of this helper set the launcher to "RunAsInvoker" in the kid's registry, so it ran with his
/// ordinary rights and asked for nothing. Without administrator rights the launcher refuses to start the game: "Game files
/// cannot be restored at this time" (both PCs, 2026-12-22). With them, on his own account, the game starts and Steam
/// accepts it. This takes the old setting off again. His registry is only there while he is signed in.
/// </summary>
public sealed class AskForAdmin(DeviceConfig cfg, ILogger<AskForAdmin> log)
{
    private const string LayersKey = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    private const string Launcher = "MarvelRivals_Launcher.exe", Layer = "RunAsInvoker";

    private DateTimeOffset _checkedAt;
    private string? _sid;

    /// <summary>Called on every round of the helper's loop; looks once a minute.</summary>
    public void Tick()
    {
        if (DateTimeOffset.Now - _checkedAt < TimeSpan.FromMinutes(1)) return;
        _checkedAt = DateTimeOffset.Now;
        try
        {
            using var k = Layers(writable: true);
            if (k is null) return;
            foreach (var exe in Launchers(k))
            {
                var now = k.GetValue(exe) as string ?? "";
                if (!now.Contains(Layer, StringComparison.OrdinalIgnoreCase)) continue;
                // Other compatibility settings on it stay. "~" only introduces the list.
                var keep = now.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t != "~" && !t.Equals(Layer, StringComparison.OrdinalIgnoreCase)).ToList();
                if (keep.Count == 0) k.DeleteValue(exe, throwOnMissingValue: false);
                else k.SetValue(exe, "~ " + string.Join(' ', keep), RegistryValueKind.String);
                log.LogInformation("{Exe} asks for administrator rights again", exe);
            }
        }
        catch (Exception ex) { log.LogWarning("could not let the game ask for administrator rights: {Msg}", ex.Message); }
    }

    /// <summary>For "Check the PC": compatibility settings on the launcher in his registry. Empty is right.</summary>
    public object Report()
    {
        using var k = Layers(writable: false);
        return k is null ? Array.Empty<object>() : Launchers(k).Select(exe => new { exe, kid = k.GetValue(exe) as string }).ToArray();
    }

    private static List<string> Launchers(RegistryKey k) =>
        k.GetValueNames().Where(n => n.EndsWith('\\' + Launcher, StringComparison.OrdinalIgnoreCase)).ToList();

    private RegistryKey? Layers(bool writable)
    {
        _sid ??= ((SecurityIdentifier)new NTAccount(cfg.KidUser).Translate(typeof(SecurityIdentifier))).Value;
        return Registry.Users.OpenSubKey($@"{_sid}\{LayersKey}", writable);
    }
}
