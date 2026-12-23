# Troubleshooting access: fixing a kid's PC without sitting at it

Lets Claude, or anyone a parent asks, run commands on a kid's PC and look at its screen through the hub. Nothing extra is
installed on the PC and no port is opened: the PC's helper asks the hub for jobs, only while a parent has access switched on.

## Turning it on and off

Dashboard, the kid's page, PC, **Troubleshooting access**. Turning it on asks for your dashboard password;
it stays on until you turn it off. Turning it off stops a running command within about half a minute and cancels waiting ones.

Commands can then be sent:

- from a signed-in dashboard on the home network, or
- with the **troubleshooting key**, from anywhere if "Away from home" is on. Make it on the same card, at home. It is shown
  once; the hub keeps only its hash. Replace or Delete ends the old key at once.

For Claude's cloud sessions: in the project's cloud environment, allow the domain of the outside address and save the key as
a network secret for that domain (header `Authorization`, value `Bearer <key>`). Never put the key in a chat, a file or this repo.

## What protects it

- Off by default, per kid, and only a parent's password turns it on. The key can't.
- The key opens `/api/fix` only: not the dashboard, the switch, or the PCs' own endpoints.
- A dashboard session from outside the house can read the log but can't send commands.
- Phones with the "security" alerts hear when access goes on, when a key is made, and when the key is used after 12 quiet hours.
- Every job needs a reason and shows in Activity, with the script and output on the PC's card. Screen pictures go after a day.

What it doesn't protect against: someone who has the key while access is on has full control of that PC. And like updates and
rules, jobs travel between the hub and the PC over plain HTTP on the home network.

## API

    GET  /api/fix                          who is online, who has access on, their computers
    POST /api/fix/<kid>/run                {"who", "why", "script", "timeout", "computer"} -> {"id"}
    GET  /api/fix/jobs/<id>?wait=50        state (pending, running, done, failed, cancelled), output, exit_code, has_picture
    GET  /api/fix/jobs/<id>/picture        the JPEG

    POST /api/fix/<kid>/site               {"site", "why"} -> {"id"}: asks the parents to allow a website
    GET  /api/fix/sites/<id>               their answer: pending, approved or declined

A website request lands on Home (and phones) like a kid's own. The key can only ask; a parent decides.

`who`:

- `admin`: Windows PowerShell 5.1 as SYSTEM.
- `kid`: the same in the kid's signed-in account. While the program allow-list is on, Windows runs it in its restricted
  mode (no `Add-Type`, few .NET calls), and `cmd.exe` or `reg.exe` started from it are closed by the lockdown.
- `screen`: a picture of his screen, no script. A game in true full screen may come out black.

Scripts are at most 10,000 characters and run 60 seconds unless `timeout` says otherwise (600 at most). For something longer,
have the script start it with `Start-Process` and look at it in a later job. One job runs at a time per PC. Output over
200,000 characters loses its middle.
