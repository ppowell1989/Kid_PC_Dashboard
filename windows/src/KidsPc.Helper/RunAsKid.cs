using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using KidsPc.Shared;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// Lets games whose start program demands administrator rights run as the kid instead.
///
/// Marvel Rivals' launcher asks Windows for administrator rights. The kid has none, so Windows asks for a parent's
/// password and then runs the game as the parent's account, while Steam runs as the kid. Steam only talks to a game
/// running as the same Windows user, so the game stops at "Failed to initialize Steam. Please check your connection"
/// (both PCs, 2026-12-21). Windows' own "RunAsInvoker" compatibility setting makes the program start with the rights of
/// whoever starts it: no password box, and the game gets fewer rights than before, not more.
///
/// Only for the games listed here, and only for programs whose own manifest asks for administrator rights. Written in
/// the kid's registry, so a parent's account is not affected. His registry is only there while he is signed in.
/// </summary>
public sealed class RunAsKid(DeviceConfig cfg, GameLibrary library, ILogger<RunAsKid> log)
{
    private const string LayersKey = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    private const string Layer = "RunAsInvoker";

    /// <summary>Steam app id -> the game's own programs (its installers and anti-cheat setup are left alone).</summary>
    private static readonly Dictionary<string, string> Games = new() { ["2767030"] = "Marvel*.exe" };   // Marvel Rivals

    private DateTimeOffset _checkedAt;
    private string? _sid;

    /// <summary>Called on every round of the helper's loop; looks once a minute.</summary>
    public void Tick()
    {
        if (DateTimeOffset.Now - _checkedAt < TimeSpan.FromMinutes(1)) return;
        _checkedAt = DateTimeOffset.Now;
        try
        {
            using var hive = KidHive(writable: true);
            if (hive is null) return;
            foreach (var exe in Programs())
            {
                if (Level(exe) != "requireAdministrator") continue;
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

    /// <summary>For "Check the PC": what each program asks for and the compatibility settings on it.</summary>
    public object Report()
    {
        using var hive = KidHive(writable: false);
        using var kid = hive?.OpenSubKey(LayersKey);
        using var all = Registry.LocalMachine.OpenSubKey(LayersKey);
        return Programs().Select(p => new { exe = p, asks_for = Level(p), kid = kid?.GetValue(p) as string, everyone = all?.GetValue(p) as string }).ToList();
    }

    private RegistryKey? KidHive(bool writable)
    {
        _sid ??= ((SecurityIdentifier)new NTAccount(cfg.KidUser).Translate(typeof(SecurityIdentifier))).Value;
        return Registry.Users.OpenSubKey(_sid, writable);
    }

    private List<string> Programs()
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 6 };
        return library.SteamInstalls()
            .Where(i => Games.ContainsKey(i.Value.AppId) && Directory.Exists(i.Key))
            .SelectMany(i => Directory.EnumerateFiles(i.Key, Games[i.Value.AppId], options))
            .ToList();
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
