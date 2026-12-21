# World of Warcraft add-ons

Add-ons go in with the CurseForge app, on the kid's own PC, by a parent.

1. On the dashboard: **Family & Devices**, the kid's card, Controls, **World of Warcraft add-ons**, **30 min**.
   The row shows for a kid with an approved World of Warcraft game, while his PC is on.
2. CurseForge opens on his screen. The first time, the PC installs it first (a few minutes) and then opens it.
3. Add, update or remove add-ons there. If the game isn't listed, add its folder by hand, for example
   `C:\Program Files (x86)\World of Warcraft\_forever_`. In a running game, type `/reload`.
4. After 30 minutes, or with **End**, CurseForge closes. The add-ons stay in the game.

How it works (`AddOns.cs` in the helper):

- The kid can't use CurseForge himself: it isn't on his screen, and the helper closes it whenever a parent
  hasn't opened it.
- CurseForge's setup installs for one account only, into `AppData\Local\Programs\CurseForge`. The helper fetches the
  newest version, checks its checksum and runs the setup silently as the kid (`CurseForgeSetup.cs`). The allow-list
  has that folder on it, so anything running from there is closed unless a parent has CurseForge open.
- It can't update itself (its updater runs from folders the allow-list refuses), so the helper updates it when a
  parent opens it.
- It runs in his Windows account, so the helper gives that account the right to change each installed WoW version's
  `Interface\AddOns` folder, and nothing else. Programs can't be started from those folders.
- **Check the PC** lists the add-ons in each version of the game (`wow_add_ons`).
