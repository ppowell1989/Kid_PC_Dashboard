<#
  End-to-end check on a Windows machine (used by CI, also runnable by hand from the repo root as admin):
  starts the hub, seeds it, runs the helper as a console app, talks to it over the named pipe
  exactly like the shell does, and starts the shell to make sure it stays up.
  Usage: .\windows\tests\Integration.ps1 -BuildDir windows\publish\win-x64
  -LauncherInstall also waits for the helper to install Battle.net by itself (minutes, and it depends on
  Blizzard's servers), so CI runs that in its own job where it cannot hold up a build.
  -AsSystem starts the helper as the SYSTEM account with no desktop, the way the installed service runs,
  instead of as the signed-in admin. That is the honest test of an installer that wants to show a window.
#>
param([Parameter(Mandatory)] [string] $BuildDir, [int] $Port = 8765, [switch] $LauncherInstall, [switch] $AsSystem)
$ErrorActionPreference = "Stop"
$fail = 0
trap {
  Write-Host "ERROR: $_" -ForegroundColor Red
  foreach ($f in "helper.out.log", "helper.err.log", "hub.err.log") {
    Write-Host "--- $f ---"; Get-Content (Join-Path $work $f) -ErrorAction SilentlyContinue | Select-Object -Last 40
  }
  exit 1
}
function Check($name, $cond, $detail = "") {
  if ($cond) { Write-Host "PASS  $name" -ForegroundColor Green }
  else { Write-Host "FAIL  $name $detail" -ForegroundColor Red; $script:fail++ }
}
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
$work = Join-Path ($env:RUNNER_TEMP ?? $env:TEMP) "kidspc-it"
Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
New-Item -ItemType Directory $work | Out-Null
$hub = "http://127.0.0.1:$Port"

# ------------------------------------------------------------------ hub
Push-Location "$root\hub"
$hash = python -m app.hashpw pw
Pop-Location
@"
timezone: America/New_York
parents: [{ name: Patrick, password_hash: "$hash" }]
kids:
  - { id: adam, name: Adam, device_token: dev-adam, extension_token: ext-adam, daily_minutes: { weekday: 90, weekend: 90 }, bedtime: { weekday: "", weekend: "" } }   # no bedtime: the checks must pass at any hour CI runs
decisions: { web_mode: allowlist, game_pass_enabled: false, friend_verification: none, remote_access: lan_only }
allowed_sites: [wikipedia.org]
managed_apps: [steam, chrome]
session_secret: integration-test-session-secret-0123456789
adguard: { enabled: false }
livekit: { url: "ws://127.0.0.1:7880", api_url: "http://127.0.0.1:9", api_key: k, api_secret: "integration-test-livekit-secret-0123456789", public_join_base: "http://127.0.0.1:$Port" }
"@ | Set-Content "$work\config.yaml" -Encoding UTF8

$env:HUB_CONFIG = "$work\config.yaml"; $env:HUB_DB = "$work\hub.db"
$hubProc = Start-Process python -ArgumentList "-m uvicorn app.main:app --port $Port" -WorkingDirectory "$root\hub" `
  -PassThru -NoNewWindow -RedirectStandardError "$work\hub.err.log" -RedirectStandardOutput "$work\hub.out.log"
for ($i = 0; $i -lt 30; $i++) { try { Invoke-RestMethod "$hub/healthz" | Out-Null; break } catch { Start-Sleep 1 } }
Check "hub starts" ($hubProc.HasExited -eq $false)

$s = New-Object Microsoft.PowerShell.Commands.WebRequestSession
Invoke-RestMethod "$hub/api/parent/login" -Method Post -WebSession $s -ContentType application/json -Body '{"name":"Patrick","password":"pw"}' | Out-Null
$g = Invoke-RestMethod "$hub/api/parent/games" -Method Post -WebSession $s -ContentType application/json `
  -Body '{"title":"Portal 2","launcher":"steam","launch_ref":"620","approved_for":["adam"]}'
Invoke-RestMethod "$hub/api/parent/games" -Method Post -WebSession $s -ContentType application/json `
  -Body '{"title":"Not For Adam","launcher":"steam","launch_ref":"999999","approved_for":[]}' | Out-Null
# A Battle.net game on a PC without Battle.net: approving it is what makes the helper fetch the launcher.
$wow = Invoke-RestMethod "$hub/api/parent/games" -Method Post -WebSession $s -ContentType application/json `
  -Body '{"title":"World of Warcraft","launcher":"battlenet","launch_ref":"WoW","approved_for":["adam"]}'
$bnExe = "${env:ProgramFiles(x86)}\Battle.net\Battle.net.exe"
# The same for Epic Games: an approved Epic game is what puts the Epic Games app on the PC.
$fn = Invoke-RestMethod "$hub/api/parent/games/from-search" -Method Post -WebSession $s -ContentType application/json `
  -Body '{"ref":"epic:Fortnite","approved_for":["adam"]}'
$epicExes = foreach ($pf in $env:ProgramFiles, ${env:ProgramFiles(x86)}) { foreach ($a in "Win64", "Win32") { "$pf\Epic Games\Launcher\Portal\Binaries\$a\EpicGamesLauncher.exe" } }

# ------------------------------------------------------------------ helper (console mode)
$dataDir = "$env:ProgramData\KidsPc"
New-Item -ItemType Directory -Force $dataDir | Out-Null
@{ hubUrl = $hub; deviceToken = "dev-adam"; kidUser = "nobody-at-console"; pollSeconds = 3; historySeconds = 5 } | ConvertTo-Json | Set-Content "$dataDir\device.json" -Encoding UTF8
Remove-Item "$dataDir\history-since.txt" -ErrorAction SilentlyContinue

# A Chrome History file for the (fake) kid, with Chrome's real table layout, so the history reader has something to send.
$hist = "C:\Users\nobody-at-console\AppData\Local\Google\Chrome\User Data\Default"
New-Item -ItemType Directory -Force $hist | Out-Null
@'
import sqlite3, sys, time
now = int((time.time() + 11644473600) * 1_000_000)   # Chrome time: microseconds since 1601
db = sqlite3.connect(sys.argv[1])
db.executescript("""
CREATE TABLE urls(id INTEGER PRIMARY KEY, url LONGVARCHAR, title LONGVARCHAR, visit_count INTEGER DEFAULT 0, typed_count INTEGER DEFAULT 0, last_visit_time INTEGER NOT NULL, hidden INTEGER DEFAULT 0);
CREATE TABLE visits(id INTEGER PRIMARY KEY, url INTEGER NOT NULL, visit_time INTEGER NOT NULL, from_visit INTEGER, transition INTEGER DEFAULT 0);
CREATE TABLE keyword_search_terms(keyword_id INTEGER NOT NULL, url_id INTEGER NOT NULL, term LONGVARCHAR NOT NULL, normalized_term LONGVARCHAR NOT NULL);
""")
db.execute("INSERT INTO urls VALUES(1,'https://www.google.com/search?q=sexy+pics&udm=14','sexy pics - Google Search',1,0,?,0)", (now,))
db.execute("INSERT INTO urls VALUES(2,'https://en.wikipedia.org/wiki/Cat','Cat - Wikipedia',1,0,?,0)", (now,))
db.execute("INSERT INTO visits VALUES(1,1,?,0,0)", (now,))
db.execute("INSERT INTO visits VALUES(2,2,?,0,0)", (now,))
db.execute("INSERT INTO keyword_search_terms VALUES(2,1,'sexy pics','sexy pics')")
db.commit()
'@ | Set-Content "$work\mkhist.py"
python "$work\mkhist.py" "$hist\History"
Remove-Item -Recurse -Force "HKLM:\SOFTWARE\Policies\Google\Chrome\URLBlocklist" -ErrorAction SilentlyContinue

if ($AsSystem) {
  $helperExe = (Resolve-Path "$BuildDir\Helper\KidsPcHelper.exe").Path
  $run = New-ScheduledTaskAction -Execute "cmd.exe" -Argument "/c `"`"$helperExe`" > `"$work\helper.out.log`" 2> `"$work\helper.err.log`"`""
  Register-ScheduledTask -TaskName "KidsPcHelperTest" -Action $run -User "SYSTEM" -RunLevel Highest -Force | Out-Null
  Start-ScheduledTask "KidsPcHelperTest"
  $helper = $null
  for ($i = 0; $i -lt 20 -and -not $helper; $i++) { Start-Sleep 1; $helper = Get-Process KidsPcHelper -ErrorAction SilentlyContinue | Select-Object -First 1 }
  if (-not $helper) { throw "the helper did not start as SYSTEM" }
  Write-Host "INFO  helper runs as SYSTEM in session $($helper.SessionId)"
} else {
  $helper = Start-Process "$BuildDir\Helper\KidsPcHelper.exe" -PassThru -NoNewWindow `
    -RedirectStandardOutput "$work\helper.out.log" -RedirectStandardError "$work\helper.err.log"
}
Start-Sleep 8
Check "helper stays up" ($helper.HasExited -eq $false) (Get-Content "$work\helper.err.log" -Raw -ErrorAction SilentlyContinue)

function Pipe($obj) {
  $c = New-Object System.IO.Pipes.NamedPipeClientStream(".", "KidsPcHelper", [System.IO.Pipes.PipeDirection]::InOut)
  $c.Connect(5000)
  $w = New-Object System.IO.StreamWriter($c); $w.AutoFlush = $true
  $r = New-Object System.IO.StreamReader($c)
  $w.WriteLine(($obj | ConvertTo-Json -Compress))
  $line = $r.ReadLine(); $c.Dispose()
  if (-not $line) { throw "helper closed the pipe without replying to $($obj.op)" }
  return $line | ConvertFrom-Json
}

$st = Pipe @{ op = "state" }
Check "pipe: state ok" $st.ok ($st | ConvertTo-Json -Depth 6)
Check "pipe: rules came from hub (kid name)" ($st.data.rules.kid.name -eq "Adam")
Check "pipe: only Adam's approved games listed" ((@($st.data.rules.games.title | Sort-Object) -join ",") -eq "Fortnite,Portal 2,World of Warcraft") ($st.data.rules.games | ConvertTo-Json)
Check "pipe: an approved Epic game puts the Epic Games app on the list of apps to install" (@($st.data.rules.managed_apps) -contains "epic") ($st.data.rules.managed_apps -join ",")
Check "pipe: an approved Battle.net game puts Battle.net on the list of apps to install" (@($st.data.rules.managed_apps) -contains "battlenet") ($st.data.rules.managed_apps -join ",")
Check "pipe: not locked with time left" ($st.data.locked -eq $false)
Check "pipe: hub reachable" ($st.data.hubReachable -eq $true)

# A game whose launcher is not on the PC yet: the kid is asked to come back, in plain words, and the shell
# is never pointed at a program that is not there (that is what put Windows' error text on his screen).
# (steam.exe appears before Steam's installer is done, so "is the file there" does not say which answer is right.)
$ins = Pipe @{ op = "install"; gameId = $g.id }
if ($ins.data.action -ne "wait") {
  Check "install approved steam game -> steam://install" ($ins.data.uri -eq "steam://install/620") ($ins | ConvertTo-Json)
} else {
  Check "install while Steam is being set up -> wait, in plain words" (-not $ins.data.uri -and $ins.data.message -match "Steam is being set up") ($ins | ConvertTo-Json)
}
$bn = Pipe @{ op = "install"; gameId = $wow.id }
$bnWaited = $bn.data.action -eq "wait"
if ($bnWaited) {
  Check "install a Battle.net game without Battle.net -> wait, in plain words" ($bn.data.action -eq "wait" -and -not $bn.data.uri -and $bn.data.message -match "Battle.net (is being set up|needs a parent)") ($bn | ConvertTo-Json)
}
$ep = Pipe @{ op = "install"; gameId = $fn.id }
if ($ep.data.action -eq "wait") {
  Check "install an Epic game without the Epic app -> wait, in plain words" (-not $ep.data.uri -and $ep.data.message -match "Epic Games (is being set up|needs a parent)") ($ep | ConvertTo-Json)
} else {
  Check "install an Epic game -> the Epic app's own install link" ($ep.data.uri -eq "com.epicgames.launcher://apps/fn%3A4fe75bbc5a674f4f9b356b5c90567da5%3AFortnite?action=install") ($ep | ConvertTo-Json)
}
$oops = Pipe @{ op = "problem"; detail = "Chrome could not start: The system cannot find the file specified." }
Check "the shell can report something that would not start" $oops.ok ($oops | ConvertTo-Json)
# The titles Chrome gave on a real kid PC (2026-12-22) for blocked pages, and pages that did open.
Add-Type -Path (Resolve-Path "$BuildDir\Helper\KidsPc.Shared.dll").Path
$read = { param($t) [KidsPc.Shared.BlockedSites]::SiteInTitle($t) }
Check "blocked page: the site is read from Chrome's title" ((& $read "www.youtube.com - Google Chrome") -eq "youtube.com" -and (& $read "example.com - Google Chrome") -eq "example.com")
Check "opened pages and new tabs aren't taken for blocked ones" (-not (& $read "Christmas - Wikipedia - Google Chrome") -and -not (& $read "New Tab - Google Chrome") -and -not (& $read "example.com"))
$only = [KidsPc.Shared.WebRules]::new("allowlist", [Collections.Generic.List[string]]@("google.com", "epicgames.com/id"), $null, $null)
$open = [KidsPc.Shared.WebRules]::new("filtered", [Collections.Generic.List[string]]@(), $null, $null)
$shutFor = { param($r, $h) [KidsPc.Shared.BlockedSites]::IsBlocked($r, $h) }
Check "blocked sites follow the rules" ((& $shutFor $only "youtube.com") -and (& $shutFor $only "notgoogle.com") -and (& $shutFor $only "epicgames.com") -and
  -not (& $shutFor $only "maps.google.com") -and -not (& $shutFor $only "www.google.com") -and -not (& $shutFor $open "youtube.com"))
# Blocked websites: the shell passes on the site's name from Chrome's title; only one the rules keep shut is reported.
foreach ($site in "youtube.com", "en.wikipedia.org") { Pipe @{ op = "site_seen"; detail = $site } | Out-Null }

# The PC's own policy file: our number goes in, everything else in it stays.
[Reflection.Assembly]::LoadFrom((Resolve-Path "$BuildDir\Helper\KidsPcHelper.dll").Path) | Out-Null

# When an update may sign the kid out, with a made-up clock: never in a game that is still starting, or in a call.
$script:upMin = 60.0
$q = [KidsPc.Helper.QuietTime]::new([Func[TimeSpan]] { [TimeSpan]::FromMinutes($script:upMin) })
$mins = { param($m) [TimeSpan]::FromMinutes($m) }
Check "updates: a helper that just started doesn't know yet whether he is busy" (-not $q.ForAWhile)
Check "updates: his screen just started and he did nothing yet, so one may go in" ($q.During((& $mins 1)))
$script:upMin = 65; Check "updates: five quiet minutes are enough" $q.ForAWhile
$q.Busy(); $script:upMin = 66.2
Check "updates: Fortnite's gap a minute after he pressed it is not a quiet moment" (-not $q.ForAWhile)
Check "updates: not right after sign-in either, once he started something" (-not $q.During((& $mins 2)))
$script:upMin = 69.9; Check "updates: still waiting just before five minutes" (-not $q.ForAWhile)
$script:upMin = 70; Check "updates: five minutes after the last game or call, one may go in" $q.ForAWhile
Check "updates: a game before the restart doesn't hold one back after it" ($q.During((& $mins 1)))
Check "the helper hears that a game is starting" ((Pipe @{ op = "game_start" }).ok)
$pa = [KidsPc.Helper.PolicyAnnouncer]
$first = $pa::WithNumber([byte[]]@(), 1)
$other = [byte[]]($first + [Text.Encoding]::Unicode.GetBytes("[other]"))
$again = $pa::WithNumber($other, 2)
Check "policy file: the number changes and the rest stays" ($again.Length -eq $other.Length -and [Text.Encoding]::Unicode.GetString($again, 8, $again.Length - 8).EndsWith("[other]") -and (Compare-Object $other $again -SyncWindow 0).Count -eq 2)
$ini = $pa::NextIni("[General]`r`ngPCUserExtensionNames=[{A}]`r`nVersion=65539`r`n")
Check "gpt.ini: one version higher, other lines kept" ($ini.Item2 -eq 65540 -and $ini.Item1 -match "gPCUserExtensionNames=\[\{A\}\]" -and $ini.Item1 -match "Version=65540") $ini.Item1

# Asking for a blocked website: the card asks the helper about it, his ask reaches the parents, and after a yes the
# website opens in the Chrome he already has open, without a restart.
$sst = Pipe @{ op = "site_state"; detail = "example.com" }
Check "blocked website: he can ask for it" ($sst.data.blocked -eq $true -and $sst.data.asked -eq $false) ($sst | ConvertTo-Json)
Check "allowed website: nothing to ask" ((Pipe @{ op = "site_state"; detail = "en.wikipedia.org" }).data.blocked -eq $false)
$chromeExe = "$env:ProgramFiles\Google\Chrome\Application\chrome.exe"
$dbg = "http://127.0.0.1:9333"
$cr = Start-Process $chromeExe -PassThru -ArgumentList "--headless=new", "--remote-debugging-port=9333", "--user-data-dir=$work\ask-chrome", "--no-first-run", "about:blank"
function PageTitle($url) {   # opens the address in a new tab and gives the title Chrome puts on it
  $t = Invoke-RestMethod "$dbg/json/new?$url" -Method Put
  $title = ""
  for ($n = 0; $n -lt 8; $n++) { Start-Sleep 1; $title = @(Invoke-RestMethod "$dbg/json/list" | ForEach-Object { $_ } | Where-Object { $_.id -eq $t.id })[0].title; if ($title -and $title -ne "about:blank") { break } }
  Invoke-RestMethod "$dbg/json/close/$($t.id)" | Out-Null
  return $title
}
for ($i = 0; $i -lt 30; $i++) { try { Invoke-RestMethod "$dbg/json/version" | Out-Null; break } catch { Start-Sleep 1 } }
$before = PageTitle "https://example.com/"
Check "Chrome itself keeps the website shut and titles the page with its name" ([KidsPc.Shared.BlockedSites]::SiteInTitle("$before - Google Chrome") -eq "example.com") "title: $before"
Start-Sleep 45   # Chrome reads its rules again once by itself soon after it starts; that must not be what opens the website
$ask = Pipe @{ op = "request"; kind = "site"; detail = "example.com"; note = "for homework" }
$row = @(Invoke-RestMethod "$hub/api/parent/requests" -WebSession $s | ForEach-Object { $_ } | Where-Object { $_.kind -eq "site" })
Check "his ask for a website reaches the parents" ($ask.ok -and $row.Count -eq 1 -and $row[0].detail -eq "example.com" -and $row[0].note -eq "for homework") ($row | ConvertTo-Json)
Check "a whole-web ask is refused" (-not (Pipe @{ op = "request"; kind = "site"; detail = "*" }).ok)
function OpensWithin($url, $what) {   # in the Chrome that is already running
  $said = Get-Date; $title = ""
  while (((Get-Date) - $said).TotalSeconds -lt 40) { $title = PageTitle $url; if ($title -eq "Example Domain") { break } }
  Check "$what opens in the running Chrome within 40 seconds (took $([int]((Get-Date) - $said).TotalSeconds) s)" ($title -eq "Example Domain") "title: $title"
}
Invoke-RestMethod "$hub/api/parent/requests/$($row[0].id)" -Method Post -WebSession $s -ContentType application/json -Body '{"approve":true}' | Out-Null
OpensWithin "https://example.com/" "after a yes the website"
Invoke-RestMethod "$hub/api/parent/sites" -Method Post -WebSession $s -ContentType application/json -Body '{"domain":"example.org"}' | Out-Null
OpensWithin "https://example.org/" "a second website a parent allows"
Check "and he isn't offered to ask again" ((Pipe @{ op = "site_state"; detail = "example.com" }).data.blocked -eq $false)
Get-CimInstance Win32_Process -Filter "Name='chrome.exe'" | Where-Object { $_.CommandLine -like "*ask-chrome*" } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }

$bad = Pipe @{ op = "install"; gameId = 9999 }
Check "install unapproved game refused" ($bad.data.action -eq "refused")

$req = Pipe @{ op = "request"; kind = "time"; detail = "15" }
Check "pipe: time request sent" $req.ok ($req | ConvertTo-Json)
$pending = Invoke-RestMethod "$hub/api/parent/requests" -WebSession $s
Check "hub received the request" (($pending | Where-Object { $_.kind -eq "time" -and $_.detail -eq "15" }) -ne $null)

$ov = Invoke-RestMethod "$hub/api/parent/overview" -WebSession $s
Check "hub saw a heartbeat" ($ov.kids[0].online -eq $true)

$bl = Get-ItemProperty "HKLM:\SOFTWARE\Policies\Google\Chrome\URLBlocklist" -ErrorAction SilentlyContinue
$al = Get-ItemProperty "HKLM:\SOFTWARE\Policies\Google\Chrome\URLAllowlist" -ErrorAction SilentlyContinue
Check "chrome allow-list mode: block *" ($bl.'1' -eq "*")
Check "chrome allow-list includes wikipedia.org" (@($al.PSObject.Properties.Value) -contains "wikipedia.org")

# Remote control from the dashboard: a message reaches the shell, pause locks, resume unlocks.
$cmd = Invoke-RestMethod "$hub/api/parent/kids/adam/commands" -Method Post -WebSession $s -ContentType application/json -Body '{"kind":"message","arg":"Dinner in 5!"}'
# The helper polls for commands between other work (Chrome history upload, app installs), so wait up to 30 s
# for the message rather than a fixed 8 s, which raced with that work on slow runners.
for ($i = 0; $i -lt 30; $i++) {
  Start-Sleep 1
  $st = Pipe @{ op = "state" }
  $act = Invoke-RestMethod "$hub/api/parent/kids/adam/activity" -WebSession $s
  if (@($st.data.messages | Where-Object { $_.text -eq "Dinner in 5!" }).Count -eq 1 -and ($act.commands | Where-Object { $_.kind -eq "message" }).state -eq "done") { break }
}
Check "parent message reaches the shell" (@($st.data.messages | Where-Object { $_.text -eq "Dinner in 5!" }).Count -eq 1) ($st.data.messages | ConvertTo-Json)
Check "command marked done on the hub" (($act.commands | Where-Object { $_.kind -eq "message" }).state -eq "done")
Invoke-RestMethod "$hub/api/parent/kids/adam/pause" -Method Post -WebSession $s -ContentType application/json -Body '{"minutes":0}' | Out-Null
Start-Sleep 8
Check "pause now locks the PC" ((Pipe @{ op = "state" }).data.locked -eq $true)
Invoke-RestMethod "$hub/api/parent/kids/adam/pause" -Method Delete -WebSession $s | Out-Null
Start-Sleep 8
Check "resume unlocks the PC" ((Pipe @{ op = "state" }).data.locked -eq $false)

# Web filter: family DNS on the adapters, Chrome secure DNS pinned to it.
$dnsSet = @(Get-DnsClientServerAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | ForEach-Object { $_.ServerAddresses }) -contains "1.1.1.3"
Check "PC uses the family DNS filter" $dnsSet (Get-DnsClientServerAddress | Out-String)
$cp = Get-ItemProperty "HKLM:\SOFTWARE\Policies\Google\Chrome"
Check "chrome secure DNS pinned to the family filter" ($cp.DnsOverHttpsMode -eq "secure" -and $cp.DnsOverHttpsTemplates -like "https://family.*")
Check "kid game search answers" ((Pipe @{ op = "game_search"; detail = "portal" }).ok)
$wowHits = Pipe @{ op = "game_search"; detail = "world of warcraft" }
Check "kid game search finds Battle.net games, with the store in the pick" (@($wowHits.data | Where-Object { $_.ref -eq "battlenet:WoWC" -and $_.store -eq "Battle.net" }).Count -eq 1) ($wowHits | ConvertTo-Json -Depth 4)
Check "PC clock follows the hub's time zone" ((Get-TimeZone).Id -eq "Eastern Standard Time") "PC is on $((Get-TimeZone).Id)"

# Chrome history reader: pages and searches reach the dashboard, flagged words light up.
$srch = @(); for ($i = 0; $i -lt 10 -and $srch.Count -eq 0; $i++) { Start-Sleep 3; $srch = @(Invoke-RestMethod "$hub/api/parent/searches/adam" -WebSession $s) }
Check "chrome history: search reached the hub and is flagged" (@($srch | Where-Object { $_.term -eq "sexy pics" -and $_.flagged -eq 1 }).Count -eq 1) (Get-Content "$work\helper.out.log" -Tail 20 | Out-String)
$pages = Invoke-RestMethod "$hub/api/parent/visits/adam" -WebSession $s
Check "chrome history: page visit reached the hub" (@($pages | Where-Object { $_.domain -eq "en.wikipedia.org" }).Count -ge 1)
$shut = @(); for ($i = 0; $i -lt 10 -and $shut.Count -eq 0; $i++) { $shut = @(Invoke-RestMethod "$hub/api/parent/visits/adam" -WebSession $s | Where-Object { $_.blocked -eq 1 }); if ($shut.Count -eq 0) { Start-Sleep 3 } }
Check "blocked website reached the hub, an allowed one is not called blocked" ($shut.Count -eq 1 -and $shut[0].domain -eq "youtube.com") ($shut | ConvertTo-Json)
$cp2 = Get-ItemProperty "HKLM:\SOFTWARE\Policies\Google\Chrome"
Check "chrome search goes to Google Web results (no AI Overview)" ($cp2.DefaultSearchProviderSearchURL -like "*udm=14*")

# Family chat both ways through the pipe.
Invoke-RestMethod "$hub/api/parent/chat" -Method Post -WebSession $s -ContentType application/json -Body '{"text":"Homework first"}' | Out-Null
$chat = Pipe @{ op = "chat"; detail = "0" }
Check "kid sees the family chat" (@($chat.data | Where-Object { $_.text -eq "Homework first" -and -not $_.mine }).Count -eq 1) ($chat | ConvertTo-Json -Depth 5)
$sent = Pipe @{ op = "chat_send"; detail = "ok fine" }
$pc = Invoke-RestMethod "$hub/api/parent/chat" -WebSession $s
Check "kid's chat reaches the parents" ($sent.ok -and @($pc | Where-Object { $_.text -eq "ok fine" -and $_.sender -eq "Adam" }).Count -eq 1) ($pc | ConvertTo-Json)

# Friend chat: a friend writes from the invite page, the kid answers with words and a picture through the pipe,
# and the parents see all of it.
$inv = Invoke-RestMethod "$hub/api/parent/invites" -Method Post -WebSession $s -ContentType application/json -Body '{"kid_id":"adam","friend_name":"Max"}'
Invoke-RestMethod "$hub/join/$($inv.code)/chat" -Method Post -ContentType application/json -Body '{"text":"hey Adam"}' | Out-Null
$convs = Pipe @{ op = "chat_convs" }
$fc = @($convs.data.convs | Where-Object { $_.kind -eq "friend" })[0]
Check "kid has a chat with his invited friend" ($fc -and $fc.title -eq "Max" -and $fc.id -notlike "*$($inv.code)*") ($convs | ConvertTo-Json -Depth 5)
$fm = Pipe @{ op = "chat"; detail = "0"; ref = $fc.id }
Check "kid sees the friend's message" (@($fm.data | Where-Object { $_.text -eq "hey Adam" -and $_.friend }).Count -eq 1) ($fm | ConvertTo-Json -Depth 5)
$png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC"   # 1x1 pixel
$pic = Pipe @{ op = "chat_picture"; detail = $png; note = "look www.example.com"; ref = $fc.id }
$shared = Invoke-RestMethod "$hub/api/parent/chat-shared" -WebSession $s
Check "kid's picture and link reach the parents" ($pic.ok -and @($shared | Where-Object { $_.picture -and $_.links -contains "www.example.com" }).Count -eq 1) ($pic, $shared | ConvertTo-Json -Depth 5)
$page = Invoke-RestMethod "$hub/join/$($inv.code)/chat"
Check "friend sees the kid's picture" (@($page.messages | Where-Object { $_.picture -and $_.sender -eq "Adam" }).Count -eq 1) ($page | ConvertTo-Json -Depth 5)

# Calls: the friend rings from their page, the kid's screen hears it through the helper and answers; then the kid rings back.
$calls = Pipe @{ op = "calls"; detail = "" }
$fid = @($calls.data.friends)[0].id
Check "kid's list of friends to call" ($fid -eq $fc.id -and @($calls.data.friends)[0].name -eq "Max") ($calls | ConvertTo-Json -Depth 5)
$rung = Invoke-RestMethod "$hub/join/$($inv.code)/call" -Method Post -ContentType application/json -Body '{"kid":"adam"}'
$in = (Pipe @{ op = "calls"; detail = "" }).data.incoming
Check "a friend's call rings on the PC" ($rung.state -eq "ringing" -and $in.id -eq $rung.id -and $in.name -eq "Max") ($rung, $in | ConvertTo-Json)
$ans = Pipe @{ op = "call_answer"; detail = "$($in.id)" }
$tok = Pipe @{ op = "voice_token"; detail = "$($in.id)" }
Check "answering gives him the room" ($ans.data.state -eq "answered" -and $tok.data.room -eq "room-adam" -and $tok.data.token) ($ans, $tok | ConvertTo-Json -Depth 5)
$back = Pipe @{ op = "call"; detail = $fid }
$live = Invoke-RestMethod "$hub/join/$($inv.code)/live"
Check "the kid's call rings on the friend's page" ($back.data.state -eq "ringing" -and $live.incoming.name -eq "Adam") ($back, $live | ConvertTo-Json -Depth 5)
Pipe @{ op = "call_cancel"; detail = "$($back.data.id)" } | Out-Null
$missed = @((Pipe @{ op = "chat_convs" }).data.convs | Where-Object { $_.id -eq $fid })[0]
Check "hanging up leaves a missed call in their chat" ((Invoke-RestMethod "$hub/join/$($inv.code)/chat").messages[-1].text -eq "Missed call") ($missed | ConvertTo-Json)
$nobody = Pipe @{ op = "call"; detail = "kid:nobody" }
Check "he can't call anyone else, and is told so plainly" (-not $nobody.ok -and $nobody.error -like "*can't call*") ($nobody | ConvertTo-Json)

# Managed apps: the helper should install Steam on its own (Chrome is preinstalled on CI runners).
$steamOk = $false
for ($i = 0; $i -lt 60 -and -not $steamOk; $i++) {
  $ov = Invoke-RestMethod "$hub/api/parent/overview" -WebSession $s
  $apps = @($ov.kids[0].apps)
  $steamOk = ($apps | Where-Object { $_.app -eq "steam" -and $_.state -eq "installed" }) -ne $null
  if (($apps | Where-Object { $_.app -eq "steam" -and $_.state -eq "failed" })) { break }
  if (-not $steamOk) { Start-Sleep 5 }
}
Check "helper installed Steam silently and reported it" $steamOk ($apps | ConvertTo-Json)
Check "steam.exe exists" (Test-Path "${env:ProgramFiles(x86)}\Steam\steam.exe")
Check "hub shows chrome installed" (($apps | Where-Object { $_.app -eq "chrome" -and $_.state -eq "installed" }) -ne $null)
$kp = $apps | Where-Object { $_.app -eq "kidspc" }
Check "helper reports its build" ($kp -ne $null -and $kp.state -eq "installed" -and $kp.detail -match "on build") ($kp | ConvertTo-Json)
$act = Invoke-RestMethod "$hub/api/parent/kids/adam/activity" -WebSession $s
Check "steam install reported in the activity feed" (($act.events | Where-Object { $_.kind -eq "app_installed" -and $_.detail -eq "steam" }) -ne $null)
# Approving Portal 2 put it on the PC's install list: with Steam there, the helper tells Steam about it by itself
# (a manifest marked "needs downloading") and reports where it stands. Nobody is signed in here, so it waits for the kid.
$acf = "${env:ProgramFiles(x86)}\Steam\steamapps\appmanifest_620.acf"
$pcRow = $null
for ($i = 0; $i -lt 20; $i++) {
  $inst = Invoke-RestMethod "$hub/api/parent/installs" -WebSession $s
  $pcRow = @($inst.pcs | Where-Object { $_.id -eq "adam" })[0]
  $p2 = @($pcRow.games | Where-Object { $_.title -eq "Portal 2" })[0]
  if ((Test-Path $acf) -and $p2.state -notin "queued") { break }
  Start-Sleep 3
}
Check "approved game: helper gave Steam its manifest by itself" ((Test-Path $acf) -and ((Get-Content $acf -Raw) -match '"StateFlags"\s+"1026"')) (Get-Content $acf -Raw -ErrorAction SilentlyContinue)
Check "unapproved game: no manifest" (-not (Test-Path "${env:ProgramFiles(x86)}\Steam\steamapps\appmanifest_999999.acf"))
Check "approved game: hub shows where it stands, in plain words" ($p2.state -in "waiting", "needs_signin" -and $p2.plain.text) ($p2 | ConvertTo-Json -Depth 4)
Write-Host "INFO  Portal 2 on the PCs page: [$($p2.plain.label)] $($p2.plain.text)"
$wowRow = @($pcRow.games | Where-Object { $_.title -eq "World of Warcraft" })[0]
Write-Host "INFO  World of Warcraft on the PCs page: state=$($wowRow.state) [$($wowRow.plain.label)] $($wowRow.plain.text)"
Check "battle.net game waits for Battle.net instead of failing" ($wowRow.state -notin "failed", "manual") ($wowRow | ConvertTo-Json -Depth 4)
Check "hub knows the PC's free space" ($pcRow.disk_free_gb -gt 0) ($pcRow | ConvertTo-Json -Depth 2)
$st = Pipe @{ op = "state" }
Check "a game Steam hasn't downloaded yet is not on the home screen" (@($st.data.installedGameIds) -notcontains $g.id) ($st.data.installedGameIds -join ",")
Check "its tile says what is really happening" ($st.data.installing."$($g.id)" -match "Starting|Waiting|Downloading|Installing") ($st.data.installing | ConvertTo-Json)
Write-Host "INFO  Portal 2 tile caption: $($st.data.installing."$($g.id)")"
Check "PCs page says what Steam is doing and when it last moved" ($p2.plain.label -ne "Waiting" -and $p2.plain.since -match "Last change") ($p2 | ConvertTo-Json -Depth 4)
if ($p2.state -eq "needs_signin") {
  Check "Steam's windows stay on screen while it needs a sign-in" (@($st.data.signInNeeded) -contains "steam") ($st.data | ConvertTo-Json -Depth 2)
}

$ins = Pipe @{ op = "install"; gameId = $g.id }
Check "install approved steam game once Steam is there -> steam://install" ($ins.data.uri -eq "steam://install/620") ($ins | ConvertTo-Json)
if ($bnWaited) {
  Check "parents are told a launcher is missing" (($act.events | Where-Object { $_.kind -eq "launcher_missing" -and $_.detail -match "World of Warcraft" }) -ne $null) ($act.events | ConvertTo-Json)
}
Check "parents are told when something would not start" (($act.events | Where-Object { $_.kind -eq "launch_failed" -and $_.detail -match "Chrome could not start" }) -ne $null) ($act.events | ConvertTo-Json)

if ($LauncherInstall) {
  # Battle.net has no silent installer. The helper runs it unattended, waits for the app to appear and
  # closes the sign-in window it leaves open. This is the only place that is tried on a real Windows.
  $bnApp = $null; $began = Get-Date; $exeAfter = $null
  for ($i = 0; $i -lt 240; $i++) {   # up to 20 minutes; the helper gives up by itself after 15
    # The installer restarts network pieces of Windows; a dropped connection to the hub here is not a result.
    try { $ov = Invoke-RestMethod "$hub/api/parent/overview" -WebSession $s } catch { Write-Host "INFO  hub did not answer once: $_"; Start-Sleep 5; continue }
    $bnApp = @($ov.kids[0].apps) | Where-Object { $_.app -eq "battlenet" }
    if (-not $exeAfter -and (Test-Path $bnExe)) { $exeAfter = [int]((Get-Date) - $began).TotalSeconds }
    if ($bnApp.state -in "installed", "failed") { break }
    Start-Sleep 5
  }
  Write-Host "INFO  Battle.net: state=$($bnApp.state) detail=$($bnApp.detail) exe=$(Test-Path $bnExe) program appeared after ${exeAfter}s, finished after $([int]((Get-Date) - $began).TotalSeconds)s"
  Get-ChildItem (Split-Path $bnExe) -ErrorAction SilentlyContinue | Select-Object -First 12 | ForEach-Object { Write-Host "INFO    $($_.Name)" }
  Get-Process "Battle.net*", "Agent" -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "INFO    still running: $($_.Name) in session $($_.SessionId)" }
  Check "helper installed Battle.net by itself and reported it" ($bnApp.state -eq "installed" -and (Test-Path $bnExe)) ($bnApp | ConvertTo-Json)
  # "installed" is only said once the installer and the sign-in window it opens have been closed.
  Check "the install left no Battle.net window or installer running" (@(Get-Process "Battle.net", "Battle.net-Setup" -ErrorAction SilentlyContinue).Count -eq 0) ((Get-Process "Battle.net*" -ErrorAction SilentlyContinue | ForEach-Object Name) -join ",")
  $bn = Pipe @{ op = "install"; gameId = $wow.id }
  Check "install a Battle.net game once Battle.net is there -> starts Battle.net" ($bn.data.action -eq "exec" -and $bn.data.uri -eq $bnExe) ($bn | ConvertTo-Json)

  # Epic: the PCs use Epic's new launcher (2026-12-18), which installs for the kid's own account, so the helper starts
  # Epic's setup as the kid. CI has nobody signed in at the screen, so it must wait for him, in plain words, and must
  # not put the old whole-PC launcher on instead.
  $epApp = $null; $began = Get-Date
  for ($i = 0; $i -lt 60; $i++) {
    try { $ov = Invoke-RestMethod "$hub/api/parent/overview" -WebSession $s } catch { Start-Sleep 5; continue }
    $epApp = @($ov.kids[0].apps) | Where-Object { $_.app -eq "epic" }
    if ($epApp.state -in "installed", "failed") { break }
    Start-Sleep 5
  }
  Write-Host "INFO  Epic: state=$($epApp.state) detail=$($epApp.detail) after $([int]((Get-Date) - $began).TotalSeconds)s"
  Check "Epic's new launcher waits for the kid to be signed in (it installs per account)" ($epApp.state -eq "failed" -and $epApp.detail -match "signed in") ($epApp | ConvertTo-Json)
  Check "the old whole-PC Epic launcher is not installed" (@($epicExes | Where-Object { Test-Path $_ }).Count -eq 0) (@($epicExes | Where-Object { Test-Path $_ }) -join ",")

  # Minecraft: approving an edition puts the Microsoft Store's Minecraft Launcher on (Java and Bedrock in one app), after
  # Xbox Gaming Services, never Mojang's old installer package any more (its Bedrock tab says "Incompatible with launcher").
  $mc = Invoke-RestMethod "$hub/api/parent/games/from-search" -Method Post -WebSession $s -ContentType application/json `
    -Body '{"ref":"minecraft:java","approved_for":["adam"]}'
  $mcExes = foreach ($pf in ${env:ProgramFiles(x86)}, $env:ProgramFiles) { "$pf\Minecraft Launcher\MinecraftLauncher.exe" }
  $mcApp = $null; $began = Get-Date
  for ($i = 0; $i -lt 240; $i++) {
    try { $ov = Invoke-RestMethod "$hub/api/parent/overview" -WebSession $s } catch { Start-Sleep 5; continue }
    $mcApp = @($ov.kids[0].apps) | Where-Object { $_.app -eq "minecraft" }
    if ($mcApp.state -in "installed", "failed") { break }
    Start-Sleep 5
  }
  Write-Host "INFO  Minecraft Launcher: state=$($mcApp.state) detail=$($mcApp.detail) after $([int]((Get-Date) - $began).TotalSeconds)s"
  Get-AppxPackage -AllUsers | Where-Object { $_.Name -like '*4297127D64EC6*' -or $_.InstallLocation -like '*Minecraft*' } | ForEach-Object { Write-Host "INFO    package: $($_.PackageFullName) at $($_.InstallLocation)" }
  Get-ChildItem "$env:SystemDrive\XboxGames" -Depth 2 -ErrorAction SilentlyContinue | Select-Object -First 15 | ForEach-Object { Write-Host "INFO    xboxgames: $($_.FullName)" }
  Get-Content "$work\helper.out.log" -ErrorAction SilentlyContinue | Select-String -Pattern "minecraft launcher|gamingservices" | Select-Object -Last 12 | ForEach-Object { Write-Host "INFO    helper: $_" }
  Check "helper never installs Mojang's old launcher" (@($mcExes | Where-Object { Test-Path $_ }).Count -eq 0) ($mcExes -join ',')
  Check "helper put the Store's Minecraft Launcher on by itself, or says the kid's screen gets its Store page" `
    ($mcApp.state -eq "installed" -or ($mcApp.state -eq "failed" -and $mcApp.detail -like "*Store page opens*") -or ($mcApp.state -eq "failed" -and $mcApp.detail -like "*Gaming Services*")) ($mcApp | ConvertTo-Json)
  $mi = Pipe @{ op = "install"; gameId = $mc.id }
  Write-Host "INFO  install Minecraft Java -> $($mi | ConvertTo-Json -Compress)"
  Check "install Minecraft Java -> the Store launcher (or its Store page), never the old launcher" `
    ($mi.data.action -eq "wait" -or ($mi.data.action -eq "uri" -and ($mi.data.uri -like "shell:AppsFolder\*" -or $mi.data.uri -eq "ms-windows-store://pdp/?ProductId=9PGW18NPBZV5"))) ($mi | ConvertTo-Json)

  # Minecraft for Windows (Bedrock) never goes through that launcher (Mojang's older one shows "Incompatible with
  # launcher" for it). Approving it puts Xbox Gaming Services on, through winget's Store source as SYSTEM, and
  # installing it opens its Microsoft Store page.
  $mb = Invoke-RestMethod "$hub/api/parent/games/from-search" -Method Post -WebSession $s -ContentType application/json `
    -Body '{"ref":"minecraft:bedrock","approved_for":["adam"]}'
  $gsApp = $null; $began = Get-Date
  for ($i = 0; $i -lt 180; $i++) {
    try { $ov = Invoke-RestMethod "$hub/api/parent/overview" -WebSession $s } catch { Start-Sleep 5; continue }
    $gsApp = @($ov.kids[0].apps) | Where-Object { $_.app -eq "gamingservices" }
    if ($gsApp.state -in "installed", "failed" -or ($gsApp.state -eq "installing" -and $gsApp.detail -like "*next time*")) { break }
    Start-Sleep 5
  }
  Write-Host "INFO  Gaming Services: state=$($gsApp.state) detail=$($gsApp.detail) after $([int]((Get-Date) - $began).TotalSeconds)s"
  Get-AppxPackage -AllUsers -Name Microsoft.GamingServices -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "INFO    package: $($_.PackageFullName)" }
  Get-Service GamingServices, GamingServicesNet -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "INFO    service: $($_.Name) $($_.Status)" }
  Get-Content "$work\helper.out.log" -ErrorAction SilentlyContinue | Select-String -Pattern "gamingservices" | Select-Object -Last 10 | ForEach-Object { Write-Host "INFO    helper: $_" }
  Get-AppxProvisionedPackage -Online | Where-Object DisplayName -eq Microsoft.GamingServices | ForEach-Object { Write-Host "INFO    provisioned: $($_.PackageName)" }
  # Installed means Windows has the Gaming Services service, not just its files (Adam's PC, 2026-12-18: files there, package
  # only staged, no service). A package set up for every account but not switched on yet waits for the next sign-in, and
  # says so; the CI machine's account never signs in again, so that also passes here.
  $gsWaits = $gsApp.state -eq "installing" -and $gsApp.detail -like "*next time*"
  Check "helper put Xbox Gaming Services on by itself (as SYSTEM): working, or set up for every account until the next sign-in" ($gsApp.state -eq "installed" -or $gsWaits) ($gsApp | ConvertTo-Json)
  if ($gsApp.state -eq "installed") {
    Check "installed Gaming Services has its Windows service" ($null -ne (Get-Service GamingServices -ErrorAction SilentlyContinue)) "no GamingServices service"
  }
  $bi = Pipe @{ op = "install"; gameId = $mb.id }
  if ($gsWaits) {
    Check "install Minecraft for Windows while Gaming Services waits -> asks him to try again shortly" ($bi.data.action -eq "wait") ($bi | ConvertTo-Json)
  } else {
    Check "install Minecraft for Windows -> its Microsoft Store page, not the launcher" ($bi.data.action -eq "uri" -and $bi.data.uri -eq "ms-windows-store://pdp/?ProductId=9NBLGGH2JHXJ") ($bi | ConvertTo-Json)
  }
}

# Remove from PC: a parent takes Portal 2 back off. With Steam closed the helper deletes Steam's record of it
# (only ever its own manifest and its folder under steamapps\common); with Steam open it waits to close Steam first.
Invoke-RestMethod "$hub/api/parent/installs/adam/$($g.id)/remove" -Method Post -WebSession $s | Out-Null
$rm = $null
for ($i = 0; $i -lt 20; $i++) {
  $rm = @((Invoke-RestMethod "$hub/api/parent/installs" -WebSession $s).pcs | Where-Object { $_.id -eq "adam" })[0].games | Where-Object { $_.game_id -eq $g.id }
  if (-not (Test-Path $acf) -and -not $rm.remove) { break }
  Start-Sleep 3
}
Write-Host "INFO  Portal 2 after Remove: state=$($rm.state) remove=$($rm.remove) [$($rm.plain.label)] $($rm.plain.text) manifest=$(Test-Path $acf)"
Check "remove from PC: manifest gone and hub says not on the PC, or waiting on Steam to close" `
  (((-not (Test-Path $acf)) -and $rm.state -eq "not_installed" -and -not $rm.remove) -or ($rm.remove -and $rm.state -eq "removing")) ($rm | ConvertTo-Json -Depth 4)
$st = Pipe @{ op = "state" }
Check "a game being removed is not on his home screen" (@($st.data.installedGameIds) -notcontains $g.id)
$act = Invoke-RestMethod "$hub/api/parent/kids/adam/activity" -WebSession $s
if (-not $rm.remove) { Check "removal shows in Activity" (($act.events | Where-Object { $_.kind -eq "game_removed" }) -ne $null) }

# Links go to Chrome: the Edge catcher must be watching (on the real PCs its first query was refused with
# "Invalid parameter", which only Check the PC showed) and the default-apps policy file must be set.
$catcher = $null
for ($i = 0; $i -lt 30; $i++) {
  $catcher = Get-Content "$work\helper.out.log" -ErrorAction SilentlyContinue | Select-String -Pattern "Edge catcher (on|stopped)" | Select-Object -Last 1
  if ($catcher) { break }
  Start-Sleep 1
}
Check "Edge catcher is watching" ("$catcher" -match "Edge catcher on") "$catcher"
$assoc = (Get-ItemProperty "HKLM:\SOFTWARE\Policies\Microsoft\Windows\System" -ErrorAction SilentlyContinue).DefaultAssociationsConfiguration
Check "default-apps policy file set" ("$assoc" -like "*default-apps.xml" -and (Test-Path "$assoc")) "$assoc"

# His time runs out in a game: it goes on a few minutes, or until he leaves it once he pressed "Finish my game".
$t0 = [DateTimeOffset]::new([DateTime]::Today.AddHours(12))   # noon: a pause that runs past midnight is treated differently, whatever hour CI runs
function Overtime($asked, $steps) {   # steps: minutes since the start, locked, why, games running. Returns the end in minutes ("-" = closed).
  $o = New-Object KidsPc.Shared.Overtime
  ($steps | ForEach-Object { $u = $o.Tick($_[1], $_[2], [int[]] $_[3], $asked, 3, 45, $t0.AddMinutes($_[0])); if ($null -eq $u) { "-" } else { [math]::Round(($u - $t0).TotalMinutes) } }) -join " "
}
$on = @(0, $false, "", @(7))
$r = Overtime $false @($on, @(1, $true, "time", @(7)), @(3.9, $true, "time", @(7)), @(4.1, $true, "time", @(7)), @(5, $true, "time", @(7)))
Check "no press: the game goes on for the grace minutes" ($r -eq "- 4 4 - -") $r
$r = Overtime $true @($on, @(1, $true, "time", @(7)), @(30, $true, "bedtime", @(7)), @(45.9, $true, "time", @(7)), @(46.1, $true, "time", @(7)))
Check "Finish my game: it goes on, bedtime or not, up to the limit" ($r -eq "- 46 46 46 -") $r
$r = Overtime $true @($on, @(1, $true, "time", @(7)), @(20, $true, "time", @(7)), @(20.5, $true, "time", @()), @(20.9, $true, "time", @(7)), @(22, $true, "time", @(8)), @(23, $true, "time", @(7)))
Check "it ends when he leaves the game, not when it blinks, and another game doesn't count" ($r -eq "- 46 46 46 46 - -") $r
$r = Overtime $true @($on, @(1, $true, "time", @(7)), @(2, $true, "paused", @(7)), @(3, $true, "time", @(7)))
Check "a parent's pause holds the minutes he has to finish, and doesn't use them up" ($r -eq "- 46 - 47") $r
$r = Overtime $false @($on, @(1, $true, "paused", @(7)), @(30, $true, "paused", @(7)), @(31, $true, "time", @(7)), @(35, $true, "time", @(7)))
Check "time is up when the pause ends: the game gets its last minutes" ($r -eq "- - - 34 -") $r
$r = Overtime $false @($on, @(1, $true, "paused", @(7)), @(1500, $true, "bedtime", @(7)))
Check "a pause that ran past midnight gives no extra minutes" ($r -eq "- - -") $r
$o = New-Object KidsPc.Shared.Overtime
$null = $o.Tick($false, "", [int[]] @(7), $false, 3, 45, $t0)
$null = $o.Tick($true, "paused", [int[]] @(7), $false, 3, 45, $t0.AddMinutes(1))
$null = $o.Tick($true, "paused", [int[]] @(7, 8), $false, 3, 45, $t0.AddMinutes(2))
Check "paused: the game that was open stays, one started later doesn't" (($o.Paused -join ",") -eq "7") ($o.Paused -join ",")
$r = Overtime $true @($on, @(1, $true, "bedtime", @()), @(2, $true, "bedtime", @(7)))
Check "not in a game when time runs out: nothing to finish" ($r -eq "- - -") $r
$fg = Pipe @{ op = "finish_game" }
Check "Finish my game is refused with time left" ($fg.ok -eq $false) ($fg | ConvertTo-Json)

# Lock: a parent sets every day to 0 minutes in Playtimes (the hub's DB owns the rules, not config.yaml).
Invoke-RestMethod "$hub/api/parent/playtimes/adam" -Method Put -WebSession $s -ContentType application/json `
  -Body '{"days":[0,1,2,3,4,5,6],"daily_minutes":0,"bedtime":"23:59","windows":[]}' | Out-Null
Start-Sleep 10
$st = Pipe @{ op = "state" }
Check "locked when out of time" ($st.data.locked -eq $true) ($st.data.rules.time | ConvertTo-Json)
$vt = Pipe @{ op = "voice_token" }
Check "voice refused while locked" ($vt.ok -eq $false)

# ------------------------------------------------------------------ shell
$shell = Start-Process "$BuildDir\Shell\KidsPcShell.exe" -PassThru
Start-Sleep 10
Check "shell stays up for 10s" ($shell.HasExited -eq $false)
try {
  Add-Type -AssemblyName System.Windows.Forms, System.Drawing
  $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
  $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  [System.Drawing.Graphics]::FromImage($bmp).CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
  $bmp.Save("$work\shell.png")
} catch { Write-Host "screenshot skipped: $_" }

# The Christmas tour, rehearsed on the real home screen: it opens, nothing skips it, and going through
# it step by step leaves him on his own games.
# From December 25 to January 1 the real tour opens by itself too, so it is marked as seen before the PC unlocks.
$tourDir = Join-Path $env:LOCALAPPDATA "KidsPc"
New-Item -ItemType Directory -Force $tourDir | Out-Null
Set-Content "$tourDir\tour.txt" "seen before"
Set-Content "$tourDir\tour-rehearsal.txt" ""
Invoke-RestMethod "$hub/api/parent/playtimes/adam" -Method Put -WebSession $s -ContentType application/json `
  -Body '{"days":[0,1,2,3,4,5,6],"daily_minutes":1440,"bedtime":"","windows":[]}' | Out-Null
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
function TourButton([string[]] $names) {
  $mine = New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $shell.Id)
  foreach ($w in [System.Windows.Automation.AutomationElement]::RootElement.FindAll("Children", $mine)) {
    foreach ($n in $names) {
      $b = $w.FindFirst("Descendants", (New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::NameProperty, $n)))
      if ($b -and -not $b.Current.IsOffscreen) { return $b }
    }
  }
}
for ($i = 0; $i -lt 40; $i++) { $on = TourButton "Show me around"; if ($on) { break }; Start-Sleep 1 }
Check "Christmas rehearsal opens on the real home screen" ($null -ne $on)
if ($on) {
  $steps = 0; $skips = 0
  while ($on -and $steps -lt 20) {
    if (TourButton "Skip, I'll explore", "Skip") { $skips++ }
    $on.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $steps++
    Start-Sleep -Milliseconds 700
    $on = TourButton "Next", "Go to my games"
  }
  Check "nothing skips the Christmas tour" ($skips -eq 0)
  Start-Sleep 7   # past the next refresh, so it would show if it opened again
  Check "Next leads through the whole tour and closes it for good" ($steps -ge 6 -and $steps -lt 20 -and $null -eq (TourButton "Show me around", "Next", "Go to my games")) "$steps presses"
}
Check "a rehearsal leaves Christmas morning alone" ((Get-Content "$tourDir\tour.txt") -eq "seen before" -and -not (Test-Path "$tourDir\tour-rehearsal.txt"))

# A parent's Pause: a program he has open goes behind the lock screen, stays running, and is back after Resume.
Add-Type -Namespace Win -Name Pause -MemberDefinition '[DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);'
$open = Start-Process charmap.exe -PassThru
for ($i = 0; $i -lt 20 -and $open.MainWindowHandle -eq 0; $i++) { Start-Sleep -Milliseconds 500; $open.Refresh() }
$window = $open.MainWindowHandle
Check "the test program has a window" ($window -ne 0 -and -not [Win.Pause]::IsIconic($window))
Invoke-RestMethod "$hub/api/parent/kids/adam/pause" -Method Post -WebSession $s -ContentType application/json -Body '{"minutes":0}' | Out-Null
for ($i = 0; $i -lt 20 -and -not [Win.Pause]::IsIconic($window); $i++) { Start-Sleep 1 }
Check "Pause: his program goes behind the lock screen and keeps running" ([Win.Pause]::IsIconic($window) -and -not $open.HasExited)
Invoke-RestMethod "$hub/api/parent/kids/adam/pause" -Method Delete -WebSession $s | Out-Null
for ($i = 0; $i -lt 20 -and [Win.Pause]::IsIconic($window); $i++) { Start-Sleep 1 }
Check "Resume: it is back as it was" (-not [Win.Pause]::IsIconic($window) -and -not $open.HasExited)
Stop-Process $open -Force -ErrorAction SilentlyContinue

Get-Process KidsPcShell -ErrorAction SilentlyContinue | Stop-Process -Force
Stop-Process $helper -Force -ErrorAction SilentlyContinue
if ($AsSystem) { Unregister-ScheduledTask -TaskName "KidsPcHelperTest" -Confirm:$false -ErrorAction SilentlyContinue }
Stop-Process $hubProc -Force -ErrorAction SilentlyContinue
Write-Host "`n--- helper log ---"; Get-Content "$work\helper.out.log" -ErrorAction SilentlyContinue | Select-Object -Last 30
if ($fail) { Write-Host "$fail check(s) failed" -ForegroundColor Red; exit 1 }
Write-Host "All checks passed" -ForegroundColor Green
