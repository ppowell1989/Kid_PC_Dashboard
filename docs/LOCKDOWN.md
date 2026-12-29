# Lockdown: what keeps the kid inside his screen

Three layers stop a kid PC from being turned into an ordinary Windows PC. All three are on by default; the
parents can switch the first two per kid on the dashboard (the kid's page, PC, "Lockdown").

## 1. Programs: installed ones only (`AppControl.cs`)

The helper writes Windows' **software restriction rules** (machine policy under
`HKLM\SOFTWARE\Policies\Microsoft\Windows\Safer\CodeIdentifiers`). They work on every Windows 11 edition,
Home included, and need no Microsoft account.

- Default: refuse. A program may start only from: Windows, Program Files (all of them), the Kids PC folder,
  `C:\XboxGames`, Windows Defender's folder, the Steam/Epic/Battle.net game folders and any extra Steam
  library, Battle.net's and Epic's own update folders (when that store is on the PC), Epic's new launcher in the kid's own
  `AppData\Local\Epic Games\Launcher` with its setup and the game folders its records name, the Minecraft Launcher's
  Java (when Minecraft is on the PC; the Store launcher and Gaming Services live under Program Files\WindowsApps
  and `C:\XboxGames`), the folder of any "direct" game, and anything a parent allowed.
- Folders inside Windows that a standard account can write to (`Windows\Temp`, `Windows\Tasks`, the printer
  spool folders and so on) are refused even though they are under Windows.
- **Administrators are exempt** (`PolicyScope = 1`): the helper, installers, Windows Update and a parent's
  *Run as administrator* are never stopped. A parent signed in to their own admin account on the kid PC is
  covered for programs they start without "Run as administrator" (Windows treats those as a standard user).
- Shortcuts (`.lnk`) are not checked; the programs they point at are.

Second line: the helper looks at every program in the kid's session every 10 seconds and closes any that sits
outside those folders (in case the rules aren't in force yet, for example before the first restart after the
update that brings them).

Every refusal and every close is reported: Activity shows "Adam tried to open *X*, which isn't an installed
program", with the full path and an **Allow this program** button. Allowed programs are listed on the
kid's page under PC, Lockdown, with Remove. A change (on, off, or a newly allowed program) reaches the PC within a minute, but
Windows keeps the rules it already read in each running program, so it is fully in force after the PC's next
restart or sign-in (the dashboard's Restart button does it). CI saw exactly this: switched off, a program
started from the same running service was still refused until that service was restarted.

Chrome downloads are already blocked by policy (`DownloadRestrictions = 3`), so the usual way a program gets
onto the PC is closed too.

## 2. Steam store closed (`SteamLock.cs`)

The helper adds a marked block to `C:\Windows\System32\drivers\etc\hosts` pointing `store.steampowered.com`,
`checkout.steampowered.com` and `help.steampowered.com` nowhere. Steam's Store pages (in the app and in the in-game
overlay) don't load. Sign-in, the library, downloads and approved games use other servers and keep working. Buying
stays with the parents (the dashboard's Buy).

**Steam gifts** (`SteamGifts.cs`, `hub/app/gifts.py`). A gift is accepted on a store page (`store.steampowered.com/gifts`),
so with the store closed Steam's gift window came up empty (both PCs, 2026-12-25). Steam writes in its `webhelper.txt` log
when it opens that window; the helper sees it and the parents get "Adam got a Steam gift" with Yes and No. Yes opens the
store on that PC for 30 minutes (`steam_store_until`), and once no game is running the PC restarts Steam, which shows
waiting gifts at every start. The whole store loads during that time. A no is quiet for 12 hours.

A game he accepted then installs by itself (`SteamLicences.cs`, `POST /api/device/steam`). Steam keeps his account's
licences in `userdata\<account>\config\licensecache`, each with how it was paid for; 8 is a gift (seen on both real PCs,
for Patrick's gifts of 2026-12-18 and their uncle's of 2026-12-26). `appcache\packageinfo.vdf` says which apps a licence holds.
The PC sends the gifts among his own licences, never the family's shared ones, and the hub approves the games: once each,
accepted within the last 7 days, add-ons left out. A game taken away later stays away. One Steam marks as adult-only
becomes a request instead. `logs\parental_log.txt` lists what Steam's Family View allows him: a gift that isn't on it
installs but won't start, so the parents get an alert and the game says "Allow it in Steam" on his PC page. The hub can't
allow it itself. Both files are Steam's own and undocumented: if Steam changes them, gifts go back to needing an approval.

**Steam friends and community** has its own switch and is **open** by default: Steam adds friends on
`steamcommunity.com` (invite links on `s.team`), so with those closed the brothers couldn't become Steam friends.
Open also means public profiles, groups and forums load, and strangers can send friend requests.

Unapproved Steam games are still closed when they start (`Enforcer.cs`), and "Add a non-Steam game" can only
add programs the allow-list already lets run.

**Not covered:** the Steam overlay's web browser can still open other sites (they go through the family DNS
filter, not Chrome's allow-list), and Steam friends chat works. The robust fix for both is a **Steam Families
child account** for each kid, with Store, Community and Chat turned off in the family's parental controls.
That needs a parent to set it up on store.steampowered.com/account/familymanagement.

## Windows Firewall doesn't ask, and lets approved games through (`GamePrograms.cs`, `GameFirewall.cs`)

The first time a game waits for incoming connections, Windows Firewall says it "has blocked some features of this app",
and allowing it takes an administrator. The firewall stays on, its question is switched off, and each approved game gets
a rule that lets it through (group "Kids PC games", removed with the game). Block rules left by an earlier question are
taken off. "Check the PC" shows it under `firewall`.

## Steam's game components install themselves (`SteamRuntimes.cs`)

Many Steam games bring Microsoft's Visual C++ along, and Steam installs it at the game's first start through a small
`.cmd` file. On Adam's PC that failed every time, so Steam asked for an administrator ("Steam Client Service") at every
start. The helper now runs the same installers ahead of time and marks them as done in Steam's list. It copies each one
to a folder the kid can't write in and only runs it if Microsoft signed it. DirectX and a game's own extras (such as an
anti-cheat) are not covered: those go to the parents' phones. "Check the PC" shows it under `steam_components`.

Microsoft's own games (Minecraft Dungeons II) bring a tool that installs Xbox Gaming Services the same way, and asked at
every start too. The helper marks that step as done once Gaming Services are on the PC, and installs them itself if they
are missing. It doesn't run the game's tool.

## Marvel Rivals needs an administrator (`AskForAdmin.cs`)

Its launcher needs administrator rights and has to run as the kid's own account:

- With a parent's password it runs as the parent while Steam runs as the kid: "Failed to initialize Steam".
- With the kid's ordinary rights (`RunAsInvoker`, tried first) it won't start the game: "Game files cannot be restored at
  this time". The game's files and the internet are fine when it says that.
- With administrator rights on his own account it works. That is what a parent's yes does (next section).

Letting Windows ask at each start made Steam and Windows show an error even when a parent had allowed it. So the helper
sets `RunAsInvoker` on the launcher: Steam's start goes through without a question. The helper then closes that copy and
starts the launcher with administrator rights. **One yes counts for every start** until the launcher gets an update.
"Check the PC" shows the setting under `run_as_kid`: `RunAsInvoker` is right.

## What wants an administrator asks the parents' phones (`AdminRequests.cs`, `hub/app/adminask.py`)

When Windows' administrator password box comes up on his screen, the helper reads which program it is about, closes the
box and sends the hub a request. The parents get an alert with Yes and No; Home also has "Allow every time".

- **Yes** starts that one program with administrator rights, as the kid's own account (Steam refuses a game that runs as
  someone else). His account stays a standard one, and no password is typed or sent. The file is checked again first:
  if it changed since it asked, it doesn't run.
- **Every time** remembers the program's path, contents and options for that kid. An update to it asks again.
- The box is closed with the code Windows uses for "someone pressed No". Killed any other way, the program that asked shows
  "cancelled due to restrictions in effect on this computer".
- **No** also turns down the same program for the next 15 minutes without another alert. Unanswered requests end after 2 hours.
- Windows' own tools (command line, registry editor and so on) are closed without asking anyone.
- "Check the PC" lists the last boxes and what became of each under `admin_boxes`.
- The box stays on the screen, for a password as before, when the hub can't be reached, while the Windows desktop is
  open for a parent, and when the helper can't tell which program it is. How it reads that isn't documented by Microsoft
  (`ConsentBox.cs`), so a Windows update could bring the box back until that file is adjusted.
- An approved program has full control of the PC while it runs. "Unknown maker" means Windows found no valid signature.

## 3. The kid screen stays up (`ShellWatchdog.cs`, `KidLockdown.cs`, the shell itself)

- The helper checks every 2 seconds (on its own loop, so a slow hub can't delay it). If the kid screen is gone,
  a new one starts in his session within about 6 seconds; if it won't stay up (twice in two minutes) he is
  signed out. It stands aside only while an update is actually signing him out to install. (Before, it was
  checked every 10 seconds from the hub loop, and not at all while an update was waiting to install.)
- Each kid screen process is given a security descriptor that lets his account look at it but not end, pause or
  change it: Task Manager (also disabled), `taskkill` or any program of his gets "Access denied".
- Alt+F4 on the home screen does nothing; it closes only when Windows signs him out or shuts down.
- The kid screen is set as his shell twice: his Winlogon `Shell` value and the "custom user interface" policy
  (`Policies\System\Shell`), which Windows reads first. The policy keys holding this and the other lockdown
  settings are made read-only for his account, owned by Administrators.

## Checked where

- CI `fresh-pc` job (`windows/tests/FreshPc.ps1`): the rules land on a clean Windows, a program copied to
  `C:\Users\Public` is refused when started as the kid while `whoami.exe` from System32 starts, the Steam
  store block is in the hosts file, and switching both off on the dashboard takes them off again.
- Not checked in CI (needs a real sign-in as the kid): the process guard, the 2-second watchdog, the read-only
  policy keys, and the refusals reaching Activity.
