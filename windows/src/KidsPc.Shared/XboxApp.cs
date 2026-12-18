namespace KidsPc.Shared;

/// <summary>
/// The Xbox app (Microsoft Store 9MV0B5HZVK9Z, package Microsoft.GamingApp): a store like Steam or Epic. Signing in to it
/// is what tells Windows which Microsoft account owns his Xbox and Minecraft games. Without that sign-in the new Minecraft
/// Launcher said "Do you own this game or app?" (0x803f8001) on Barrett's PC, 2026-12-18, and offered "See in Xbox App".
/// Patrick: "you need to add the Xbox app just like Steam and Epic so we can get signed in properly".
/// </summary>
public static class XboxApp
{
    public const string ProductId = "9MV0B5HZVK9Z";
    public const string StoreUri = "ms-windows-store://pdp/?ProductId=" + ProductId;
    public const string PackageName = "Microsoft.GamingApp";

    /// <summary>Its app id (AUMID) when the Xbox app is registered for the account whose classes key this is, else null.</summary>
    public static string? AppId(Microsoft.Win32.RegistryKey? classes)
    {
        try
        {
            using var packages = classes?.OpenSubKey(Minecraft.RepositoryPackages);
            if (packages is null) return null;
            foreach (var full in packages.GetSubKeyNames())
            {
                if (!full.StartsWith(PackageName + "_", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = full.Split('_');
                if (parts.Length < 5) continue;
                using var pkg = packages.OpenSubKey(full);
                var app = pkg?.GetSubKeyNames().FirstOrDefault(k => !k.Equals("Capabilities", StringComparison.OrdinalIgnoreCase)) ?? "Microsoft.Xbox.App";
                return $"{parts[0]}_{parts[^1]}!{app}";
            }
        }
        catch { /* not readable: not set up as far as we can tell */ }
        return null;
    }

    /// <summary>For the shell, running as the kid.</summary>
    public static string? AppIdForMe()
    {
        using var classes = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes");
        return AppId(classes);
    }

    /// <summary>For the helper (SYSTEM): the kid's registered packages, readable while he is signed in.</summary>
    public static string? AppIdFor(string sid)
    {
        using var classes = Microsoft.Win32.Registry.Users.OpenSubKey(sid + "_Classes");
        return AppId(classes);
    }

    /// <summary>Whether the Xbox app is on the PC at all: its package folder (only SYSTEM can list WindowsApps), or set up
    /// for whoever runs this.</summary>
    public static bool OnPc()
    {
        try
        {
            if (Directory.Exists(Minecraft.WindowsApps) && Directory.EnumerateDirectories(Minecraft.WindowsApps, PackageName + "_*").Any()) return true;
        }
        catch { /* the kid can't list WindowsApps */ }
        return AppIdForMe() is not null;
    }
}
