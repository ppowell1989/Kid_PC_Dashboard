<#
  New-PC setup, end to end, on a clean Windows machine (CI's windows-latest runner, which has never seen
  a kid PC): starts a hub with the build on it, makes a setup code the way the dashboard does, then runs
  the exact line a parent pastes, in Windows PowerShell 5.1 like the Terminal on a new PC.
  Checks the result the way Windows will use it at the next start. Runs the line twice: re-running
  must be safe, because that is the advice when anything goes wrong.
  Usage (admin, from the repo root): .\windows\tests\FreshPc.ps1 -BuildDir bundle
#>
param([Parameter(Mandatory)] [string] $BuildDir, [int] $Port = 8766, [string] $KidUser = "barrett")
$ErrorActionPreference = "Stop"
$fail = 0
function Check($name, $cond, $detail = "") {
  if ($cond) { Write-Host "PASS  $name" -ForegroundColor Green }
  else { Write-Host "FAIL  $name $detail" -ForegroundColor Red; $script:fail++ }
}
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
$work = Join-Path ($env:RUNNER_TEMP ?? $env:TEMP) "kidspc-fresh"
Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
New-Item -ItemType Directory $work | Out-Null
# The hub must be reached at an address other than 127.0.0.1, like a real PC reaching the TrueNAS.
$ip = (Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -notlike "127.*" -and $_.IPAddress -notlike "169.254.*" } | Select-Object -First 1).IPAddress
$hub = "http://${ip}:$Port"
Check "a clean machine: no kid account yet" (-not (Get-LocalUser $KidUser -ErrorAction SilentlyContinue))
Check "a clean machine: no helper yet" (-not (Get-Service KidsPcHelper -ErrorAction SilentlyContinue))

# ------------------------------------------------------------------ hub, with this build on it
Push-Location "$root\hub"
$hash = python -m app.hashpw pw
Pop-Location
@"
timezone: America/New_York
parents: [{ name: Patrick, password_hash: "$hash" }]
kids:
  - { id: $KidUser, name: Barrett, device_token: dev-fresh-0123456789, extension_token: ext-fresh-0123456789 }
decisions: { web_mode: allowlist, game_pass_enabled: false, friend_verification: none, remote_access: lan_only }
lan_cidrs: ["$ip/32", "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"]
managed_apps: [steam, chrome]
dns_filter: none
session_secret: fresh-pc-test-session-secret-0123456789
adguard: { enabled: false }
livekit: { url: "ws://127.0.0.1:7880", api_url: "http://127.0.0.1:9", api_key: k, api_secret: "fresh-pc-test-livekit-secret-0123456789", public_join_base: "$hub" }
"@ | Set-Content "$work\config.yaml" -Encoding UTF8
New-Item -ItemType Directory "$work\updates" | Out-Null
Compress-Archive "$BuildDir\*" "$work\updates\kidspc-win-x64.zip"
$zip = Get-Item "$work\updates\kidspc-win-x64.zip"
@{ version = ($env:GITHUB_SHA ?? "0000000000local"); sha256 = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower(); size = $zip.Length } |
  ConvertTo-Json | Set-Content "$work\updates\x64.json"

$env:HUB_CONFIG = "$work\config.yaml"; $env:HUB_DB = "$work\hub.db"; $env:HUB_DISABLE_POLLERS = "1"
New-NetFirewallRule -DisplayName "kidspc hub test" -Direction Inbound -Protocol TCP -LocalPort $Port -Action Allow | Out-Null
$hubProc = Start-Process python -ArgumentList "-m uvicorn app.main:app --host 0.0.0.0 --port $Port" -WorkingDirectory "$root\hub" `
  -PassThru -NoNewWindow -RedirectStandardError "$work\hub.err.log" -RedirectStandardOutput "$work\hub.out.log"
for ($i = 0; $i -lt 30; $i++) { try { Invoke-RestMethod "$hub/healthz" | Out-Null; break } catch { Start-Sleep 1 } }
Check "hub starts" (-not $hubProc.HasExited)

# ------------------------------------------------------------------ the parent's side: Set up a new PC
$s = New-Object Microsoft.PowerShell.Commands.WebRequestSession
Invoke-RestMethod "$hub/api/parent/login" -Method Post -WebSession $s -ContentType application/json -Body '{"name":"Patrick","password":"pw"}' | Out-Null
$setup = Invoke-RestMethod "$hub/api/parent/kids/$KidUser/setup-code" -Method Post -WebSession $s
Write-Host "Dashboard line: $($setup.command)"
Check "dashboard gives one line to paste" ($setup.command -eq "irm $hub/setup/$($setup.code) | iex")
Check "the hub has the build for it" ($setup.builds.x64)

# ------------------------------------------------------------------ the PC's side: paste the line (twice)
$env:KIDSPC_KID_PASSWORD = "Fresh-Pc-Test-9!"   # stands in for the password the parent types at the prompt
$env:KIDSPC_NO_RESTART = "1"                   # a CI machine can't restart; a real PC does here
foreach ($run in 1, 2) {
  $sw = [Diagnostics.Stopwatch]::StartNew()
  powershell.exe -NoProfile -Command $setup.command *>&1 | Tee-Object "$work\setup-run$run.log" | Out-Host
  $out = Get-Content "$work\setup-run$run.log" -Raw
  Check "run $run of the pasted line finishes with 'PC is ready' ($([int]$sw.Elapsed.TotalSeconds) s)" ($out -match "PC is ready") ($out | Select-String "FAIL" | Out-String)
}

# ------------------------------------------------------------------ what Windows will use at the next start
$acct = Get-LocalUser $KidUser -ErrorAction SilentlyContinue
Check "kid account exists" ($null -ne $acct)
Check "kid account is not an administrator" (-not ((net localgroup (Get-LocalGroup -SID S-1-5-32-544).Name) -contains $KidUser))
$prof = Get-CimInstance Win32_UserProfile -Filter "SID='$($acct.SID.Value)'"
Check "kid profile made without signing in" ($prof -and (Test-Path "$($prof.LocalPath)\NTUSER.DAT"))
reg load "HKU\FreshKid" "$($prof.LocalPath)\NTUSER.DAT" | Out-Null
try {
  $shell = (Get-ItemProperty "Registry::HKEY_USERS\FreshKid\Software\Microsoft\Windows NT\CurrentVersion\Winlogon" -ErrorAction SilentlyContinue).Shell
  Check "kid shell replaces Explorer for him" ($shell -eq "C:\Program Files\KidsPc\Shell\KidsPcShell.exe") $shell
  Check "Task Manager off for him" ((Get-ItemProperty "Registry::HKEY_USERS\FreshKid\Software\Microsoft\Windows\CurrentVersion\Policies\System").DisableTaskMgr -eq 1)
  Check "Windows key shortcuts and Quick Settings off for him" ((Get-ItemProperty "Registry::HKEY_USERS\FreshKid\Software\Microsoft\Windows\CurrentVersion\Policies\Explorer").NoWinKeys -eq 1 -and (Get-ItemProperty "Registry::HKEY_USERS\FreshKid\Software\Policies\Microsoft\Windows\Explorer").DisableControlCenter -eq 1)
} finally { [gc]::Collect(); reg unload "HKU\FreshKid" | Out-Null }
Check "shell installed" (Test-Path "C:\Program Files\KidsPc\Shell\KidsPcShell.exe")
Check "helper service running" ((Get-Service KidsPcHelper).Status -eq "Running")
Check "helper starts with Windows" ((Get-Service KidsPcHelper).StartType -eq "Automatic")
$dev = Get-Content "$env:ProgramData\KidsPc\device.json" -Raw | ConvertFrom-Json
Check "device.json points at the hub" ($dev.hubUrl -eq $hub -and $dev.deviceToken -eq "dev-fresh-0123456789" -and $dev.kidUser -eq $KidUser)
$acl = (Get-Acl "$env:ProgramData\KidsPc\device.json").Access | ForEach-Object { $_.IdentityReference.Value }
Check "device token hidden from the kid" (-not ($acl -match "Users|$KidUser|Everyone")) ($acl -join ", ")

$wl = Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"
Check "signs $KidUser in by himself" ($wl.AutoAdminLogon -eq "1" -and $wl.DefaultUserName -eq $KidUser) "$($wl.AutoAdminLogon) $($wl.DefaultUserName)"
Check "no plain-text password in the registry" ($null -eq $wl.DefaultPassword)
Check "no ForceAutoLogon (parents can still sign in)" ($null -eq $wl.ForceAutoLogon)
Add-Type -AssemblyName System.DirectoryServices.AccountManagement
$ctx = New-Object System.DirectoryServices.AccountManagement.PrincipalContext([System.DirectoryServices.AccountManagement.ContextType]::Machine)
Check "the kid's password works" ($ctx.ValidateCredentials($KidUser, $env:KIDSPC_KID_PASSWORD))
Check "Chrome policies on" ((Get-ItemProperty "HKLM:\SOFTWARE\Policies\Google\Chrome").IncognitoModeAvailability -eq 1)
Check "Steam installed by the helper" (Test-Path "${env:ProgramFiles(x86)}\Steam\steam.exe")

# ------------------------------------------------------------------ the parent's dashboard sees the new PC
$kid = $null
for ($i = 0; $i -lt 12; $i++) {
  $kid = (Invoke-RestMethod "$hub/api/parent/overview" -WebSession $s).kids | Where-Object id -eq $KidUser
  if ($kid.online) { break }; Start-Sleep 5
}
Check "dashboard shows the PC online" ($kid.online)
$pc = $kid.apps | Where-Object app -eq "kidspc"
Check "dashboard shows the PC's build" ($pc -and $pc.detail -match "build") ($pc | ConvertTo-Json -Compress)
Check "dashboard shows Steam installed" (($kid.apps | Where-Object app -eq "steam").state -eq "installed") ($kid.apps | ConvertTo-Json -Compress)
$act = Invoke-RestMethod "$hub/api/parent/kids/$KidUser/activity" -WebSession $s
Check "dashboard activity says setup ran on this PC" ($act.events | Where-Object { $_.kind -eq "pc_setup" -and $_.detail -match $env:COMPUTERNAME })

# ------------------------------------------------------------------ a real sign-in as the kid, as Windows will do it
# Windows starts the per-user shell from his registry; here we start the same program as him to prove it
# comes up and reaches the helper. (A CI machine can't restart into automatic sign-in.)
# Not a hard check: a CI runner's desktop belongs to the runner's own account, so another account's window may not open there.
$cred = New-Object System.Management.Automation.PSCredential($KidUser, (ConvertTo-SecureString $env:KIDSPC_KID_PASSWORD -AsPlainText -Force))
try {
  $sh = Start-Process "C:\Program Files\KidsPc\Shell\KidsPcShell.exe" -Credential $cred -LoadUserProfile -PassThru -WorkingDirectory "C:\Program Files\KidsPc\Shell"
  Start-Sleep 15
  if ($sh.HasExited) { Write-Host "NOTE  kid shell started as $KidUser but exited ($($sh.ExitCode)) on the CI desktop" -ForegroundColor Yellow }
  else { Write-Host "PASS  kid shell starts as $KidUser and stays up" -ForegroundColor Green; $sh | Stop-Process -Force }
} catch { Write-Host "NOTE  could not start the shell as $KidUser on the CI desktop: $($_.Exception.Message)" -ForegroundColor Yellow }

# ------------------------------------------------------------------ lockdown: the program allow-list and the Steam store
# Both are on by default. The helper writes Windows' software restriction rules (administrators exempt) and closes the
# Steam store in the hosts file once it has the hub's rules.
$safer = "HKLM:\SOFTWARE\Policies\Microsoft\Windows\Safer\CodeIdentifiers"
$hostsFile = "$env:SystemRoot\System32\drivers\etc\hosts"
$sp = $null
for ($i = 0; $i -lt 12; $i++) { $sp = Get-ItemProperty $safer -ErrorAction SilentlyContinue; if ($sp) { break }; Start-Sleep 5 }
Check "program allow-list on (default refuse, administrators exempt)" ($sp -and $sp.DefaultLevel -eq 0 -and $sp.PolicyScope -eq 1) ($sp | Out-String)
$rules = @(Get-ChildItem "$safer\262144\Paths" -ErrorAction SilentlyContinue | ForEach-Object { (Get-ItemProperty $_.PSPath).ItemData })
Check "Program Files and the kid screen's folder allowed" (($rules -contains $env:ProgramFiles) -and ($rules -contains "C:\Program Files\KidsPc")) ($rules -join "; ")
$denied = @(Get-ChildItem "$safer\0\Paths" -ErrorAction SilentlyContinue | ForEach-Object { (Get-ItemProperty $_.PSPath).ItemData })
Check "Windows' own writable folders refused" ($denied -contains "$env:SystemRoot\Temp") ($denied -join "; ")
Check "Steam store closed in the hosts file" ((Get-Content $hostsFile -Raw) -match "0\.0\.0\.0 store\.steampowered\.com")
Check "Steam community open, so friends can be added" (-not ((Get-Content $hostsFile -Raw) -match "steamcommunity"))

# A Steam gift: Steam's log says it opened its gift window, a parent says yes, and the store opens for a while.
$steamLogs = "${env:ProgramFiles(x86)}\Steam\logs"
New-Item -ItemType Directory -Force $steamLogs | Out-Null
"[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] CreatingView 1 browser:65536 popup:196610 url:https://store.steampowered.com/gifts" | Add-Content "$steamLogs\webhelper.txt"
$gift = $null
for ($i = 0; $i -lt 12; $i++) { try { $gift = Invoke-RestMethod "$hub/api/parent/requests" -WebSession $s | ForEach-Object { $_ } | Where-Object { $_.kind -eq "gift" } | Select-Object -First 1 } catch { Write-Host "asked again: $($_.Exception.Message)" }   # the helper is still changing network settings: a connection can drop
  if ($gift) { break }; Start-Sleep 5 }
Check "a waiting Steam gift asks the parents" ([bool]$gift)
if ($gift) {
  Invoke-RestMethod "$hub/api/parent/requests/$($gift.id)" -Method Post -WebSession $s -ContentType application/json -Body '{"approve":true}' | Out-Null
  for ($i = 0; $i -lt 12; $i++) { if (-not ((Get-Content $hostsFile -Raw) -match "store\.steampowered")) { break }; Start-Sleep 5 }
  Check "a yes opens the Steam store" (-not ((Get-Content $hostsFile -Raw) -match "store\.steampowered"))
  Invoke-RestMethod "$hub/api/parent/kids/$KidUser/lockdown" -Method Put -WebSession $s -ContentType application/json -Body '{"steam_store":false}' | Out-Null
  for ($i = 0; $i -lt 12; $i++) { if ((Get-Content $hostsFile -Raw) -match "store\.steampowered") { break }; Start-Sleep 5 }
  Check "the Steam store closes again" ((Get-Content $hostsFile -Raw) -match "store\.steampowered")
}

# The gift he accepted installs by itself: made-up Steam files say his account has one, next to a game that is only shared
# with him, and Family View doesn't allow it. The hub gets the game's store page from its cache, not from Steam.
python "$root\windows\tests\steam_gift_files.py" "${env:ProgramFiles(x86)}\Steam" "$work\hub.db"
$pc = $null
for ($i = 0; $i -lt 18; $i++) { try { $pc = (Invoke-RestMethod "$hub/api/parent/installs" -WebSession $s).pcs | Where-Object { $_.id -eq $KidUser } } catch { Write-Host "asked again: $($_.Exception.Message)" }
  if ($pc.games | Where-Object { $_.title -eq "Spelunky 2" }) { break }; Start-Sleep 5 }
$gifted = $pc.games | Where-Object { $_.title -eq "Spelunky 2" }
Check "an accepted Steam gift goes on the install list by itself" ($gifted.install -eq $true) ($pc | ConvertTo-Json -Depth 5)
Check "a game shared with him doesn't" (-not ($pc.games | Where-Object { $_.title -eq "Shared Game" }))
Check "Family View doesn't allow it yet, and the hub knows" ($gifted.family_view_blocked -eq $true) ($gifted | ConvertTo-Json -Depth 5)

# What a real kid would try: a program copied somewhere he can write, started as him. Windows must refuse it,
# while a program from Windows' own folder still starts.
$stray = "C:\Users\Public\kidspc-stray.exe"
Copy-Item "$env:SystemRoot\System32\whoami.exe" $stray -Force
function RunAsKid($exe) {
  try {
    $p = Start-Process $exe -Credential $cred -WorkingDirectory "C:\Users\Public" -WindowStyle Hidden -PassThru -Wait -ErrorAction Stop
    return "exit $($p.ExitCode)"
  } catch { return "refused: $($_.Exception.Message)" }
}
$ok = RunAsKid "$env:SystemRoot\System32\whoami.exe"
Write-Host "      as $KidUser, whoami from System32: $ok"
if ($ok -ne "exit 0") { Write-Host "NOTE  this runner can't start programs as $KidUser ($ok); the refusal checks are skipped" -ForegroundColor Yellow }
else {
  $r = RunAsKid $stray
  Check "a program from a folder he can write is refused" ($r -like "refused*") $r
}

# ------------------------------------------------------------------ a game that asks for administrator rights (Marvel Rivals)
# Its start program needs an administrator. The helper sets it to start without Windows' question; AdminAsk.ps1 covers
# how it then gets the rights. A stand-in with the same demand, name and Steam record; nothing of the real game.
$apps = "${env:ProgramFiles(x86)}\Steam\steamapps"
$game = "$apps\common\MarvelRivals"
New-Item -ItemType Directory $game -Force | Out-Null
'class P { static int Main() { return 7; } }' | Set-Content "$work\p.cs"
'<assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0"><trustInfo xmlns="urn:schemas-microsoft-com:asm.v3"><security><requestedPrivileges><requestedExecutionLevel level="requireAdministrator" uiAccess="false"/></requestedPrivileges></security></trustInfo></assembly>' | Set-Content "$work\p.manifest"
$launcher = "$game\MarvelRivals_Launcher.exe"
& "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo "/out:$launcher" "/win32manifest:$work\p.manifest" "$work\p.cs" | Out-Host
# Start it the way Steam does: as the kid, from a program of his. 7 = it ran; 740 = Windows wants an administrator.
# (A small program, not PowerShell: the allow-list puts PowerShell in its restricted mode, which can't do this.)
$starter = "$game\Starter.exe"
"class S { static int Main() { try { var i = new System.Diagnostics.ProcessStartInfo(@`"$launcher`"); i.UseShellExecute = false; using (var p = System.Diagnostics.Process.Start(i)) { p.WaitForExit(); return p.ExitCode; } } catch (System.ComponentModel.Win32Exception e) { return e.NativeErrorCode; } } }" | Set-Content "$work\s.cs"
& "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo "/out:$starter" "$work\s.cs" | Out-Host
function StartGameAsKid {
  $p = Start-Process $starter -Credential $cred -LoadUserProfile -WorkingDirectory "C:\Users\Public" -WindowStyle Hidden -PassThru
  if (-not $p.WaitForExit(60000)) { $p | Stop-Process -Force; return "timed out" }
  return $p.ExitCode
}
if ($ok -eq "exit 0") {
  Invoke-RestMethod "$hub/api/parent/games" -Method Post -WebSession $s -ContentType application/json -Body (@{ title = "Marvel Rivals"; launcher = "steam"; launch_ref = "2767030"; approved_for = @($KidUser) } | ConvertTo-Json) | Out-Null
  # What Windows leaves behind when a standard user meets the firewall's question: a rule that blocks the game.
  $netsh = "TCP Query User{0A1B2C3D-0000-4000-8000-000000000002}$launcher"
  netsh advfirewall firewall add rule name="$netsh" dir=in action=block program="$launcher" protocol=TCP | Out-Null
  $before = StartGameAsKid
  Check "before: Windows wants an administrator for the game" ($before -eq 740) $before
  # Only now does the helper learn the game is installed. His registry is there while a program of his runs.
  $stay = Start-Process powershell.exe -ArgumentList "-NoProfile -Command Start-Sleep 300" -Credential $cred -LoadUserProfile -WorkingDirectory "C:\Users\Public" -WindowStyle Hidden -PassThru
  "`"AppState`"`n{`n`t`"appid`"`t`t`"2767030`"`n`t`"name`"`t`t`"Marvel Rivals`"`n`t`"StateFlags`"`t`t`"4`"`n`t`"installdir`"`t`t`"MarvelRivals`"`n}" | Set-Content "$apps\appmanifest_2767030.acf"
  $layers = "Registry::HKEY_USERS\$($acct.SID.Value)\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers"
  # A setting of his own on it has to stay.
  if (-not (Test-Path $layers)) { New-Item $layers -Force | Out-Null }
  Set-ItemProperty $layers -Name $launcher -Value "~ HIGHDPIAWARE"
  $layer = $null
  for ($i = 0; $i -lt 24; $i++) { $layer = (Get-ItemProperty $layers -ErrorAction SilentlyContinue).$launcher; if ($layer -match "RunAsInvoker") { break }; Start-Sleep 5 }
  Check "the helper sets the game to start without the question and keeps his own setting" ($layer -eq "~ HIGHDPIAWARE RunAsInvoker") $layer
  $after = StartGameAsKid
  Check "after: the game starts without Windows asking" ($after -eq 7) $after
  $stay | Stop-Process -Force -ErrorAction SilentlyContinue

  # The firewall stays on, stops asking, and lets the approved game through.
  $fw = $null
  for ($i = 0; $i -lt 12; $i++) { $fw = Get-NetFirewallRule -Group "Kids PC games" -ErrorAction SilentlyContinue; if ($fw) { break }; Start-Sleep 5 }
  $prof = Get-NetFirewallProfile
  Check "the firewall no longer asks" (-not ($prof | Where-Object NotifyOnListen -ne "False")) ($prof | Format-Table Name, Enabled, NotifyOnListen | Out-String)
  Check "the approved game is let through" ($fw | Where-Object { $_.DisplayName -eq "Kids PC game: $launcher" -and $_.Action -eq "Allow" -and $_.Direction -eq "Inbound" }) ($fw | Out-String)
  Check "the block Windows' question left is gone" (-not (Get-NetFirewallRule -DisplayName $netsh -ErrorAction SilentlyContinue))
}

# ------------------------------------------------------------------ the Microsoft components Steam's games bring along
# The helper installs them ahead of Steam and writes down that they are done, so Steam doesn't ask for an administrator.
# Real folder layout and Microsoft's real Visual C++ 2013 setup; the 2012 one is a fake, like a kid could put there.
$redist = "${env:ProgramFiles(x86)}\Steam\steamapps\common\Steamworks Shared\_CommonRedist"
$done = "HKLM:\SOFTWARE\WOW6432Node\Valve\Steam\Apps\CommonRedist"
function Redist($folder, $key, $name) {
  New-Item -ItemType Directory "$redist\$folder" -Force | Out-Null
  $k = "HKEY_LOCAL_MACHINE\Software\Valve\Steam\Apps\CommonRedist\$key".Replace("\", "\\")
  "`"InstallScript`"`n{`n`t`"Run Process`"`n`t{`n`t`t`"$name`"`n`t`t{`n`t`t`t`"HasRunKey`"`t`t`"$k`"`n`t`t`t`"process 1`"`t`t`"x.cmd`"`n`t`t}`n`t}`n}" | Set-Content "$redist\$folder\installscript.vdf"
}
New-Item -ItemType Directory "$redist\vcredist\2013", "$redist\vcredist\2012" -Force | Out-Null
Invoke-WebRequest "https://aka.ms/highdpimfc2013x86enu" -OutFile "$redist\vcredist\2013\vcredist_x86.exe" -UseBasicParsing
"class F { static void Main() { System.IO.File.WriteAllText(@`"$work\fake-ran.txt`", `"x`"); } }" | Set-Content "$work\f.cs"
& "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo "/out:$redist\vcredist\2012\vcredist_x86.exe" "$work\f.cs" | Out-Host
Redist "vcredist\2012" "vcredist\2012" "x86 Update 4"
Redist "DotNet\4.8" ".NET\4.8" "4.8"
Redist "vcredist\2013" "vcredist\2013" "x86 12.0.30501"
$vc = $null
for ($i = 0; $i -lt 36; $i++) { $vc = (Get-ItemProperty "$done\vcredist\2013" -ErrorAction SilentlyContinue)."x86 12.0.30501"; if ($vc) { break }; Start-Sleep 5 }
Check "a game's Visual C++ is installed before Steam asks" ($vc -eq 1 -and (Test-Path "$env:SystemRoot\SysWOW64\msvcr120.dll")) $vc
Check "what Windows already has is marked as done" ((Get-ItemProperty "$done\.NET\4.8" -ErrorAction SilentlyContinue)."4.8" -eq 1)
Start-Sleep 5
Check "a setup that isn't Microsoft's is not run" (-not (Test-Path "$work\fake-ran.txt") -and -not (Get-ItemProperty "$done\vcredist\2012" -ErrorAction SilentlyContinue)."x86 Update 4")
# Windows can hold on to a setup for a moment after it ends; the helper's next look, a minute later, takes it off.
for ($i = 0; $i -lt 30; $i++) { $left = Get-ChildItem $env:ProgramFiles -Filter "KidsPc-setup-*"; if (-not $left) { break }; Start-Sleep 5 }
Check "no setup files stay behind" (-not $left) ($left | Out-String)

# Minecraft Dungeons II's own setup step (Microsoft's GamingRepair), copied from the real game. Gaming Services are made up
# here: a service entry that points at a file, which is what the helper looks at.
$svc = "HKLM:\SYSTEM\CurrentControlSet\Services\GamingServices"
$madeUp = -not (Test-Path $svc)
if ($madeUp) {
  Copy-Item "$redist\vcredist\2012\vcredist_x86.exe" "$work\GamingServices.exe"
  New-Item $svc -Force | Out-Null
  New-ItemProperty $svc ImagePath -Value "$work\GamingServices.exe" -PropertyType String -Force | Out-Null
}
$d2 = "${env:ProgramFiles(x86)}\Steam\steamapps\common\Minecraft Dungeons II"
New-Item -ItemType Directory $d2 -Force | Out-Null
$step = @'
"InstallScript"
{
	"Run Process"
	{
		"GamingRuntime"
		{
			"HasRunKey"		"HKEY_LOCAL_MACHINE\\Software\\Minecraft Dungeons II\\GamingRepair"
			"process 1"		"cmd.exe"
			"command 1"		"/c start \"Gaming Runtime Installer\" /b /wait \"%INSTALLDIR%\\Engine\\Extras\\ThirdPartyNotUE\\GamingRepair\\exe\\GamingRepair.exe\" scenarioExternal"
		}
	}
}
'@
# A step like it that writes somewhere else must be left alone. First, so it has been seen once the real one is done.
$step.Replace("Minecraft Dungeons II\\GamingRepair", "Kids PC test\\Other") | Set-Content "$d2\installscript-a.vdf"
$step | Set-Content "$d2\installscript-gamingrepair.vdf"
$gr = $null
for ($i = 0; $i -lt 30; $i++) { $gr = (Get-ItemProperty "HKLM:\SOFTWARE\WOW6432Node\Minecraft Dungeons II\GamingRepair" -ErrorAction SilentlyContinue).GamingRuntime; if ($gr) { break }; Start-Sleep 5 }
Check "Minecraft Dungeons II's setup step is marked as done before Steam asks" ($gr -eq 1) $gr
Check "a setup step that writes somewhere else is left alone" (-not (Test-Path "HKLM:\SOFTWARE\WOW6432Node\Kids PC test"))
Remove-Item -Recurse -Force $d2
if ($madeUp) { Remove-Item -Recurse -Force $svc }

# A parent switches both off on the dashboard: the rules come off the PC again.
Invoke-RestMethod "$hub/api/parent/kids/$KidUser/lockdown" -Method Put -WebSession $s -ContentType application/json -Body '{"app_control":false,"steam_store":true,"steam_community":false}' | Out-Null
for ($i = 0; $i -lt 18; $i++) { if (-not (Test-Path $safer) -and -not ((Get-Content $hostsFile -Raw) -match "steampowered")) { break }; Start-Sleep 5 }
Check "allow-list off from the dashboard takes the rules off" (-not (Test-Path $safer))
Check "Steam store opened from the dashboard" (-not ((Get-Content $hostsFile -Raw) -match "steampowered"))
Check "Steam community closed from the dashboard" ((Get-Content $hostsFile -Raw) -match "0\.0\.0\.0 steamcommunity\.com")
if ($ok -eq "exit 0") {
  # Windows keeps the rules it read in each running program until that program ends; programs started as him by
  # the runner come from the Secondary Logon service, so start a fresh one (on a PC: his next sign-in).
  Restart-Service seclogon -Force -ErrorAction SilentlyContinue
  $r = RunAsKid $stray
  Check "with the allow-list off, the same program starts" ($r -eq "exit 0") $r
}
$act = Invoke-RestMethod "$hub/api/parent/kids/$KidUser/activity" -WebSession $s
Check "activity says the allow-list was switched" ($act.events | Where-Object { $_.kind -eq "app_control" })

# ------------------------------------------------------------------ troubleshooting access, through the installed service
function Fix($who, $script, $timeout = 60) {
  $b = @{ who = $who; why = "CI check"; script = $script; timeout = $timeout } | ConvertTo-Json
  $id = (Invoke-RestMethod "$hub/api/fix/$KidUser/run" -Method Post -WebSession $s -ContentType application/json -Body $b).id
  for ($i = 0; $i -lt 4; $i++) { $j = Invoke-RestMethod "$hub/api/fix/jobs/${id}?wait=30" -WebSession $s; if ($j.state -notin "pending", "running") { break } }
  return $j
}
$refused = try { Fix "admin" "whoami"; $false } catch { $_.Exception.Response.StatusCode.value__ -eq 409 }
Check "troubleshooting is off until a parent turns it on" $refused
Invoke-RestMethod "$hub/api/parent/kids/$KidUser/fix" -Method Put -WebSession $s -ContentType application/json -Body '{"on":true,"password":"pw"}' | Out-Null
$j = Fix "admin" "whoami; 'caf' + [char]0xe9; Write-Error 'a problem'; exit 3"
Check "a troubleshooting command runs as SYSTEM; output, errors and exit code come back" `
  ($j.output -match "nt authority\\system" -and $j.output -match "caf$([char]0xe9)" -and $j.output -match "a problem" -and $j.exit_code -eq 3 -and $j.state -eq "failed") ($j | ConvertTo-Json)
$j = Fix "admin" "'x' * 300000; 'the end'"
Check "long output keeps its end" ($j.state -eq "done" -and $j.output -match "left out" -and $j.output.EndsWith("the end")) "$($j.state) $($j.output.Length)"
$j = Fix "admin" "'started'; Start-Sleep 300" 5
Check "a command that hangs is stopped at its time limit" ($j.state -eq "failed" -and $j.output -match "started" -and $j.output -match "stopped after 5 seconds") ($j | ConvertTo-Json)
$sw = [Diagnostics.Stopwatch]::StartNew()
$j = Fix "admin" "Start-Process ping.exe '-n 60 127.0.0.1' -NoNewWindow; 'left it running'"
Check "a program left running doesn't hold up the answer" ($j.state -eq "done" -and $j.output -match "left it running" -and $sw.Elapsed.TotalSeconds -lt 45) ($j | ConvertTo-Json)
$j = Fix "screen" ""
Check "a screen picture with the kid not signed in says so" ($j.state -eq "failed" -and $j.output -match "Nobody is signed in as $KidUser") ($j | ConvertTo-Json)
Invoke-RestMethod "$hub/api/parent/kids/$KidUser/fix" -Method Put -WebSession $s -ContentType application/json -Body '{"on":false}' | Out-Null
$off = try { Fix "admin" "whoami"; $false } catch { $_.Exception.Response.StatusCode.value__ -eq 409 }
Check "troubleshooting off again: nothing runs" $off
Check "what it printed is not left on the PC" (@(Get-ChildItem "$env:ProgramData\KidsPc\fix" -File).Count -le 1)

Get-Content "$work\hub.err.log" -Tail 20 -ErrorAction SilentlyContinue
$hubProc | Stop-Process -Force -ErrorAction SilentlyContinue
if ($fail) { Write-Host "$fail check(s) failed" -ForegroundColor Red; exit 1 }
Write-Host "New-PC setup: all checks passed" -ForegroundColor Green
