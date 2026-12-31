# Minecraft on the kids' PCs

Minecraft is the fifth store, after Steam, Battle.net, Epic Games and PC Game Pass. The hub knows its two editions:

- `minecraft:java`: Minecraft: Java Edition, through Mojang's **Minecraft Launcher**
- `minecraft:bedrock`: Minecraft for Windows (Bedrock), straight from the **Microsoft Store**

Bedrock never goes through the launcher. The launcher the PC can install by itself (`MinecraftInstaller.msi`) is Mojang's
older one, and for today's Bedrock its Bedrock tab says "Minecraft for Windows cannot be launched with this version of
the Launcher" and "Incompatible with launcher" (seen on Adam's PC, 2026-12-02, launcher 3.45). The new launcher is an
Xbox games package that only the Store or an installer with a tick box and an Install button can put on, so it isn't
used at all.

Both editions come with one purchase on a Microsoft account, "Minecraft: Java & Bedrock Edition for PC". PC Game Pass
includes it too.

## What the PC does by itself

- **Installs the Minecraft Launcher** the first time a kid has Java Edition approved. Mojang's Windows installer package
  (`MinecraftInstaller.msi`) runs silently as SYSTEM. The kid's account then gets write rights in the launcher's own
  folder, because the launcher updates itself while running as him.
- **Installs Xbox Gaming Services** the first time a kid has Bedrock approved. It comes from the Store through
  winget (`winget install --id 9MWPM2CQNLHN --source msstore`), run as SYSTEM, silently. When winget thinks it is
  already there and stops (Adam's PC, 2026-12-18: exit 0x8A15002B, "no applicable update", while nothing was installed),
  the helper runs `winget repair` for it, and then asks the Store's install service (AppInstallManager) directly for every
  account on the PC (`GamingServicesSetup.cs`). "Check the PC" shows what Windows says about the package, its services,
  what winget lists, and each step's output under `gaming_services`.
- **Opens Minecraft for Windows' Microsoft Store page on his screen** (`ms-windows-store://pdp/?ProductId=9NBLGGH2JHXJ`)
  when Bedrock isn't on the PC yet. Pressing Install there once, with the Store signed in to his Microsoft account (the
  one that has Minecraft), puts it on. The tile and the PCs page say "Press Install in the Microsoft Store". After 30
  minutes without it, the PCs page says so and Try again opens the page again.
- **Opens the launcher on his screen** when Java Edition isn't on the PC yet. The launcher has no way to be
  told "install this" from outside. On first use someone signs in with the kid's Microsoft account. After that,
  pressing **Play** there once downloads Java Edition.
  The PCs page shows "Needs Minecraft sign-in" until the sign-in is done.
- **Sign in button** on the PCs page. It opens the launcher on the kid's screen for 15 minutes. The launcher shows
  "signed in" once its account list (`%APPDATA%\.minecraft\launcher_accounts*.json`) has an account in it.
- **Launches** Bedrock straight from its `minecraft:` link, and only once Windows has an app for that link. Before
  then, the tile opens the Store page instead, so he never sees Windows' "You'll need a new app" box. Java opens the
  launcher, and he presses Play.
- **Closes an edition that isn't approved.** Java is recognised by the launcher's own Java runtime (`javaw.exe`).
  Bedrock is recognised as `Minecraft.Windows.exe`.
- **Never removes Minecraft by itself.** His worlds are saved next to the game files.

## What a parent does once

1. **Sign in on each PC** with the kid's Microsoft account. A sign-in code may be emailed to his Gmail, and it shows
   on the hub's Home.
2. **Xbox family settings** (the Xbox Family Settings app, or family.microsoft.com). Minecraft follows these for an
   under-13 account: multiplayer, Realms, chat, and joining friends' worlds.

## Proven on CI (2026-11-30)

The helper downloaded `launcher.mojang.com/download/MinecraftInstaller.msi` (Minecraft Launcher 2.0.0.0) and installed it
silently as SYSTEM in about 10 seconds, to `C:\Program Files (x86)\Minecraft Launcher\MinecraftLauncher.exe`.

## Found on CI (2026-12-02)

- `https://aka.ms/minecraftClientGameCoreWindows` serves `MinecraftInstaller.exe` (the new launcher's installer,
  Microsoft-signed). It ignores `/quiet` and waits for someone to tick the licence box and press INSTALL, so it can't
  be run by itself.
- The new launcher (9PGW18NPBZV5) and Minecraft for Windows (9NBLGGH2JHXJ) are Xbox games packages (MSIXVC), which
  winget's Store source doesn't offer. Gaming Services (9MWPM2CQNLHN) is an ordinary Store package, and winget
  installs it silently.

## Guesses to check on a real PC

Each one is marked `GUESS` in `windows/src/KidsPc.Shared/Minecraft.cs` and `GameDeployer.cs`:
- the launcher needs write rights in its own folder for its self-update;
- the account list's file names and its `accounts` key;
- where Bedrock installs now (`C:\XboxGames\Minecraft for Windows`, or the older Store package in WindowsApps);
- the paths of the launcher's Java runtime.

## The Microsoft Store launcher replaces Mojang's old one (2026-12-18)

On the real PCs the old launcher (`MinecraftInstaller.msi`) opened for Java and its Bedrock tab said "Incompatible with
launcher" / "Download the New Launcher". Patrick: "there should be a launcher that works for both." So:

- The helper's `minecraft` app is now the **Microsoft Store Minecraft Launcher** (product `9PGW18NPBZV5`, an Xbox games
  package): Xbox Gaming Services first, then the Store's install service for every account, then winget
  (`MinecraftLauncherSetup.cs`). It is free, so no one's purchase is needed.
- The shell starts it by its app id (`shell:AppsFolder\<family>!<app>`, read from the kid's registered packages), for the
  Java tile, the bar's Stores menu and sign-in. While it isn't set up for him, the old launcher (if on the PC) still plays
  Java; with neither, his screen shows the Store launcher's page, where one press of Install puts it on.
- Once the Store launcher is set up for the kid, the old launcher is uninstalled (msiexec /x). Worlds stay in `.minecraft`.
- "Check the PC" has a `minecraft_launcher` section: where Windows has it, the app id for the kid, and each install step.

## The boys' own modded server ("Ships and Ores")

A Minecraft Java server on the TrueNAS that matches the "Ships and Ores" profile on both kid PCs: Minecraft 1.20.1, Forge 47.4.32
and the same six mod files.

    sudo bash deploy/truenas-minecraft-setup.sh <pool> [port]      # port 25566 unless you name another

- Home network only: don't forward the port. Only the accounts in `whitelist.json` can join.
- To let someone else in, on the TrueNAS: `sudo docker exec minecraft-ships rcon-cli whitelist add <Minecraft name>`.
- The boys keep their things when they die (`keepInventory`), set each time the server starts.
- The world is in `/mnt/<pool>/apps/minecraft-ships/data`; nightly copies are in `backups` beside it and are kept a week.
- Running the script again keeps the world. Change mods here and on both PCs together, or the game refuses to join.
