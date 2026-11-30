# Minecraft on the kids' PCs

Minecraft is the fifth store, after Steam, Battle.net, Epic Games and PC Game Pass. It comes through Mojang's own
**Minecraft Launcher**. The hub knows its two editions:

- `minecraft:java`: Minecraft: Java Edition
- `minecraft:bedrock`: Minecraft for Windows (Bedrock)

Both editions come with one purchase on a Microsoft account, "Minecraft: Java & Bedrock Edition for PC". PC Game Pass
includes it too.

## What the PC does by itself

- **Installs the Minecraft Launcher** the first time a kid has an approved edition. Mojang's Windows installer package
  (`MinecraftInstaller.msi`) runs silently as SYSTEM. The kid's account then gets write rights in the launcher's own
  folder, because the launcher updates itself while running as him.
- **Opens the launcher on his screen** when an approved edition isn't on the PC yet. The launcher has no way to be
  told "install this" from outside. On first use someone signs in with the kid's Microsoft account. After that,
  pressing **Play** (Java) or **Install** (Bedrock) there once downloads the game, and the kid's tile says which one to press.
  The PCs page shows "Needs Minecraft sign-in" until the sign-in is done.
- **Sign in button** on the PCs page. It opens the launcher on the kid's screen for 15 minutes. The launcher shows
  "signed in" once its account list (`%APPDATA%\.minecraft\launcher_accounts*.json`) has an account in it.
- **Launches** Bedrock straight from its `minecraft:` link. Java opens the launcher, and he presses Play.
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

## Guesses to check on a real PC

Each one is marked `GUESS` in `windows/src/KidsPc.Shared/Minecraft.cs` and `GameDeployer.cs`:
- the launcher needs write rights in its own folder for its self-update;
- the account list's file names and its `accounts` key;
- where Bedrock installs now (`C:\XboxGames\Minecraft for Windows`, or the older Store package in WindowsApps);
- the paths of the launcher's Java runtime.
