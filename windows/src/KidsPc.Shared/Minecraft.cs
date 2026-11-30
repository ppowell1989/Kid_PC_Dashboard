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

    /// <summary>Starts Minecraft for Windows (Bedrock) directly, once it is installed.</summary>
    public const string BedrockUri = "minecraft:";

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
