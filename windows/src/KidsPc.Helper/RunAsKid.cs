using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using KidsPc.Shared;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// Lets approved games whose own programs demand administrator rights run as the kid instead.
///
/// Marvel Rivals' launcher asks Windows for administrator rights. The kid has none, so Windows asks for a parent's
/// password and then runs the game as the parent's account, while Steam runs as the kid. Steam only talks to a game
/// running as the same Windows user, so the game stops at "Failed to initialize Steam. Please check your connection"
/// (both PCs, 2026-12-21). Windows' own "RunAsInvoker" compatibility setting makes the program start with the rights of
/// whoever starts it: no password box, and the game gets fewer rights than before, not more.
///
/// For every game in <see cref="GamePrograms"/>, and only for programs whose own manifest asks for administrator rights.
/// Written in the kid's registry, so a parent's account is not affected. His registry is only there while he is signed in.
/// </summary>
public sealed class RunAsKid(DeviceConfig cfg, GamePrograms programs, ILogger<RunAsKid> log)
{
    private const string LayersKey = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    private const string Layer = "RunAsInvoker";

    private readonly Dictionary<string, (DateTime Written, string Level)> _levels = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _checkedAt;
    private string? _sid;
    private IReadOnlyList<string>? _seen;

    /// <summary>Called on every round of the helper's loop; looks when a game came or went, and once a minute.</summary>
    public void Tick()
    {
        if (ReferenceEquals(_seen, programs.Current) && DateTimeOffset.Now - _checkedAt < TimeSpan.FromMinutes(1)) return;
        _seen = programs.Current;
        _checkedAt = DateTimeOffset.Now;
        try
        {
            using var hive = KidHive(writable: true);
            if (hive is null) return;
            foreach (var exe in programs.Current)
            {
                if (LevelOf(exe) != "requireAdministrator") continue;
                using var k = hive.CreateSubKey(LayersKey, writable: true);
                var now = k.GetValue(exe) as string ?? "";
                if (now.Contains(Layer, StringComparison.OrdinalIgnoreCase)) continue;
                k.SetValue(exe, Merge(now), RegistryValueKind.String);
                log.LogInformation("{Exe} asks for administrator rights: it runs as the kid from now on", exe);
            }
        }
        catch (Exception ex) { log.LogWarning("could not set games to run as the kid: {Msg}", ex.Message); }
    }

    /// <summary>Keeps other compatibility settings; "run as administrator" is the opposite of what is wanted.</summary>
    private static string Merge(string now)
    {
        var keep = now.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t != "~" && !t.Equals("RUNASADMIN", StringComparison.OrdinalIgnoreCase));
        return string.Join(' ', new[] { "~" }.Concat(keep).Append(Layer));
    }

    /// <summary>For "Check the PC": the programs that ask for more than the kid's own rights, and the settings on them.</summary>
    public object Report()
    {
        using var hive = KidHive(writable: false);
        using var kid = hive?.OpenSubKey(LayersKey);
        using var all = Registry.LocalMachine.OpenSubKey(LayersKey);
        return programs.Current
            .Select(p => new { exe = p, asks_for = LevelOf(p), kid = kid?.GetValue(p) as string, everyone = all?.GetValue(p) as string })
            .Where(p => p.asks_for is "requireAdministrator" or "highestAvailable" || p.kid is not null || p.everyone is not null)
            .ToList();
    }

    /// <summary>Reading a program's manifest means opening the file, so it is read again only when the file changed.</summary>
    private string LevelOf(string exe)
    {
        var written = File.GetLastWriteTimeUtc(exe);
        lock (_levels)
        {
            if (_levels.TryGetValue(exe, out var known) && known.Written == written) return known.Level;
            var level = Level(exe);
            _levels[exe] = (written, level);
            return level;
        }
    }

    private RegistryKey? KidHive(bool writable)
    {
        _sid ??= ((SecurityIdentifier)new NTAccount(cfg.KidUser).Translate(typeof(SecurityIdentifier))).Value;
        return Registry.Users.OpenSubKey(_sid, writable);
    }

    // ---- the rights a program asks for, from the manifest inside it

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32.dll", EntryPoint = "FindResourceW")] private static extern IntPtr FindResource(IntPtr module, IntPtr name, IntPtr type);
    [DllImport("kernel32.dll")] private static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll")] private static extern IntPtr LockResource(IntPtr data);
    [DllImport("kernel32.dll")] private static extern uint SizeofResource(IntPtr module, IntPtr resource);

    private const uint AsDataOnly = 0x2 | 0x20;     // LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE: nothing in it runs
    private const int ManifestType = 24, ProgramManifest = 1;

    /// <summary>"requireAdministrator", "highestAvailable", "asInvoker", or "" when the program doesn't say.</summary>
    private static string Level(string exe)
    {
        var module = LoadLibraryEx(exe, IntPtr.Zero, AsDataOnly);
        if (module == IntPtr.Zero) return "";
        try
        {
            var res = FindResource(module, ProgramManifest, ManifestType);
            if (res == IntPtr.Zero) return "";
            var data = LockResource(LoadResource(module, res));
            var bytes = new byte[SizeofResource(module, res)];
            if (data == IntPtr.Zero || bytes.Length == 0) return "";
            Marshal.Copy(data, bytes, 0, bytes.Length);
            // Visual Studio's standard manifest lists every level in a comment (Terraria's may be one): only the real setting counts.
            var text = Regex.Replace(Encoding.UTF8.GetString(bytes), "<!--.*?-->", "", RegexOptions.Singleline);
            return new[] { "requireAdministrator", "highestAvailable", "asInvoker" }.FirstOrDefault(l => text.Contains(l, StringComparison.OrdinalIgnoreCase)) ?? "";
        }
        finally { FreeLibrary(module); }
    }
}
