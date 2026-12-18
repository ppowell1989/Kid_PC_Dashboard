namespace KidsPc.Shared;

/// <summary>
/// The Minecraft Launcher (Mojang's own app for every Minecraft on PC), used by both the helper (installing it, what
/// is running, sign-in) and the shell (starting it). It is the fifth store next to Steam, Battle.net, Epic and Game Pass.
/// A game is named by its edition, which is the hub's launch_ref: "java" (Minecraft: Java Edition) or "bedrock"
/// (Minecraft for Windows). One purchase ("Minecraft: Java &amp; Bedrock Edition for PC") has both.
///
/// The launcher signs in with the kid's Microsoft account and downloads the game itself the first time someone presses
/// Play (Java) or Install (Bedrock) in it. Nothing outside the launcher can tell it to do that.
///
/// GUESS where marked: from how the launcher has behaved for years, not from anything Mojang documents.
/// </summary>
public static class Minecraft
{
    private static readonly string Pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static readonly string Pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    private static readonly string SystemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

    /// <summary>Mojang's Windows installer package, which installs the launcher for the whole PC. GUESS: still served
    /// (it has been since 2020; minecraft.net now points people at the Microsoft Store copy first).</summary>
    public const string InstallerUrl = "https://launcher.mojang.com/download/MinecraftInstaller.msi";

    /// <summary>Where the installer package puts the launcher: Program Files (x86)\Minecraft Launcher (GUESS: or
    /// Program Files on a newer package). Nothing in these folders is a game, except the Java runtime it downloads.</summary>
    public static readonly string[] LauncherFolders = [Path.Combine(Pf86, "Minecraft Launcher"), Path.Combine(Pf, "Minecraft Launcher")];

    private static IEnumerable<string> Candidates() => LauncherFolders.Select(f => Path.Combine(f, "MinecraftLauncher.exe"));

    /// <summary>MinecraftLauncher.exe, wherever this PC's installer put it.</summary>
    public static string LauncherExe => Candidates().FirstOrDefault(File.Exists) ?? Candidates().First();

    public static bool LauncherInstalled => Candidates().Any(File.Exists);

    public static bool IsLauncherPath(string path) =>
        LauncherFolders.Any(f => path.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    /// <summary>The editions the hub knows, by their launch_ref.</summary>
    public static readonly string[] Editions = ["java", "bedrock"];

    public static bool IsEdition(string s) => Editions.Contains(s, StringComparer.OrdinalIgnoreCase);

    /// <summary>The kid's game folder (%APPDATA%\.minecraft): Java's versions, worlds and the launcher's account list.</summary>
    public static string GameDir(string profile) => Path.Combine(profile, "AppData", "Roaming", ".minecraft");

    /// <summary>The launcher's list of signed-in Microsoft accounts, in the game folder: {"accounts": {id: {...}}, ...}.
    /// The Microsoft Store copy of the launcher keeps its own file beside it. GUESS at the keys.</summary>
    public static readonly string[] AccountFiles = ["launcher_accounts.json", "launcher_accounts_microsoft_store.json"];

    /// <summary>Starts Minecraft for Windows (Bedrock) directly, once it is installed. Bedrock never goes through the
    /// launcher above: Mojang's Windows installer package is the old launcher, which can't start today's Bedrock
    /// ("Incompatible with launcher"; seen on Adam's PC 2026-12-02 with launcher 3.45).</summary>
    public const string BedrockUri = "minecraft:";

    /// <summary>Minecraft for Windows (Bedrock) in the Microsoft Store (package Microsoft.MinecraftUWP_8wekyb3d8bbwe, an
    /// Xbox games package). Its Install button puts it on for the Microsoft account that owns it, without an admin.</summary>
    public const string BedrockStoreId = "9NBLGGH2JHXJ";
    public const string BedrockStoreUri = "ms-windows-store://pdp/?ProductId=" + BedrockStoreId;

    /// <summary>Xbox Gaming Services: what installs and runs Xbox games packages (Bedrock, the new launcher). Installing
    /// it needs an admin, so the helper puts it on first, from the Store through winget (seen working on CI 2026-12-02).</summary>
    public const string GamingServicesStoreId = "9MWPM2CQNLHN";

    private static string WindowsApps => Path.Combine(Pf, "WindowsApps");

    /// <summary>GamingServices.exe of the newest Gaming Services package on the PC, or "" (run as SYSTEM: the kid's
    /// account can't list WindowsApps).</summary>
    public static string GamingServicesExe()
    {
        try
        {
            var found = Directory.EnumerateDirectories(WindowsApps, "Microsoft.GamingServices_*_8wekyb3d8bbwe")
                .Select(d => Path.Combine(d, "GamingServices.exe")).Where(File.Exists).OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (found is not null) return found;
        }
        catch { /* try the service below */ }
        // The package can live elsewhere (another drive the Store installs to): the Gaming Services service says where.
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\GamingServices");
            var image = (k?.GetValue("ImagePath") as string ?? "").Trim();
            if (image.StartsWith('"')) image = image[1..].Split('"')[0];
            return image != "" && File.Exists(image) ? image : "";
        }
        catch { return ""; }
    }

    /// <summary>Whether Gaming Services actually works here: its program is on the PC AND Windows has its service. On Adam's
    /// PC (2026-12-18) the package was only "staged" (files on disk, not set up for any account), so it had no service and
    /// Xbox games can't install, though GamingServices.exe was there.</summary>
    public static bool GamingServicesReady() => GamingServicesExe() != "" && GamingServicesServiceExists();

    public static bool GamingServicesServiceExists()
    {
        try { using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\GamingServices"); return k is not null; }
        catch { return false; }
    }

    /// <summary>winget.exe from App Installer, for SYSTEM (which has no winget on its path). Newest version for this PC's
    /// processor first, or "" when App Installer isn't there.</summary>
    public static string WingetExe()
    {
        try
        {
            var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";
            return Directory.EnumerateDirectories(WindowsApps, "Microsoft.DesktopAppInstaller_*_8wekyb3d8bbwe")
                .Select(d => (Dir: d, Exe: Path.Combine(d, "winget.exe")))
                .Where(x => File.Exists(x.Exe))
                .OrderByDescending(x => x.Dir.Contains($"_{arch}__", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(x => Version.TryParse(Path.GetFileName(x.Dir).Split('_')[1], out var v) ? v : new Version())
                .Select(x => x.Exe).FirstOrDefault() ?? "";
        }
        catch { return ""; }
    }

    /// <summary>Minecraft for Windows (Bedrock) moved from a Store package (Microsoft.MinecraftUWP in WindowsApps) to an
    /// Xbox games folder install in 2025. GUESS at the folder: C:\XboxGames\Minecraft for Windows.</summary>
    public static string BedrockFolder => Path.Combine(SystemDrive, "XboxGames", "Minecraft for Windows");

    /// <summary>Whether Bedrock is on the PC. Run as SYSTEM: the kid's account can't list WindowsApps.</summary>
    public static bool BedrockInstalled()
    {
        try
        {
            if (File.Exists(Path.Combine(BedrockFolder, "Content", "Minecraft.Windows.exe"))) return true;
            var apps = Path.Combine(Pf, "WindowsApps");
            return Directory.Exists(apps) && Directory.EnumerateDirectories(apps, "Microsoft.MinecraftUWP_*").Any();
        }
        catch { return false; }
    }

    /// <summary>Which edition a running program is: Minecraft.Windows.exe is Bedrock; java(w).exe from the launcher's
    /// own Java runtime (in its folder, in .minecraft, or in the Store launcher's package data) is Java. Else null.</summary>
    public static string? EditionOf(string path)
    {
        var file = Path.GetFileName(path);
        if (file.Equals("Minecraft.Windows.exe", StringComparison.OrdinalIgnoreCase)) return "bedrock";
        if (file.Equals("javaw.exe", StringComparison.OrdinalIgnoreCase) || file.Equals("java.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (IsLauncherPath(path)
                || path.Contains(@"\.minecraft\", StringComparison.OrdinalIgnoreCase)
                || path.Contains(@"\Microsoft.4297127D64EC6_", StringComparison.OrdinalIgnoreCase))   // the Store launcher's package
                return "java";
        }
        return null;
    }

    public static string Title(string edition) => edition.ToLowerInvariant() switch
    {
        "bedrock" => "Minecraft for Windows",
        _ => "Minecraft: Java Edition",
    };
}
