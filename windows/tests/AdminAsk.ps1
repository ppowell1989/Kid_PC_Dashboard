<#
  Administrator requests end to end on a Windows machine (CI's windows-latest): a standard account starts a program that
  demands an administrator, Windows puts up its real password box, and the answer comes from the parent's dashboard.
  Usage (admin, from the repo root): .\windows\tests\AdminAsk.ps1
#>
param([int] $Port = 8767)
$ErrorActionPreference = "Stop"
$fail = 0
function Check($name, $cond, $detail = "") {
  if ($cond) { Write-Host "PASS  $name" -ForegroundColor Green }
  else { Write-Host "FAIL  $name $detail" -ForegroundColor Red; $script:fail++ }
}
function Until($seconds, $what) { for ($i = 0; $i -lt $seconds; $i++) { $r = & $what; if ($r) { return $r }; Start-Sleep 1 }; return $null }
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
$work = "C:\kidspc-adminask"
New-Item -ItemType Directory $work -Force | Out-Null
icacls $work /grant "*S-1-1-0:(OI)(CI)M" | Out-Null
$hub = "http://127.0.0.1:$Port"

# ---- hub
Push-Location "$root\hub"; $hash = python -m app.hashpw pw; Pop-Location
@"
timezone: America/New_York
parents: [{ name: Patrick, password_hash: "$hash" }]
kids:
  - { id: adam, name: Adam, device_token: dev-adam, extension_token: ext-adam }
decisions: { web_mode: allowlist, game_pass_enabled: false, friend_verification: none, remote_access: lan_only }
session_secret: admin-ask-test-session-secret-0123456789
adguard: { enabled: false }
livekit: { url: "ws://127.0.0.1:7880", api_url: "http://127.0.0.1:9", api_key: k, api_secret: "admin-ask-test-livekit-secret-0123456789", public_join_base: "$hub" }
"@ | Set-Content "$work\config.yaml" -Encoding UTF8
$env:HUB_CONFIG = "$work\config.yaml"; $env:HUB_DB = "$work\hub.db"
$hubProc = Start-Process python -ArgumentList "-m uvicorn app.main:app --port $Port" -WorkingDirectory "$root\hub" -PassThru -NoNewWindow `
  -RedirectStandardError "$work\hub.err.log" -RedirectStandardOutput "$work\hub.out.log"
Until 30 { try { Invoke-RestMethod "$hub/healthz" | Out-Null; $true } catch { $false } } | Out-Null
$s = New-Object Microsoft.PowerShell.Commands.WebRequestSession
Invoke-RestMethod "$hub/api/parent/login" -Method Post -WebSession $s -ContentType application/json -Body '{"name":"Patrick","password":"pw"}' | Out-Null
function Waiting { @(Invoke-RestMethod "$hub/api/parent/requests" -WebSession $s | ForEach-Object { $_ }) }
function Decide($id, $body) { Invoke-RestMethod "$hub/api/parent/requests/$id" -Method Post -WebSession $s -ContentType application/json -Body ($body | ConvertTo-Json) | Out-Null }

# ---- a "game installer" that demands an administrator and writes down how it ran, and a program that opens it like a launcher does
$csc = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$tool = "$work\CoolGameSetup.exe"
@'
using System.IO; using System.Security.Principal;
[assembly: System.Reflection.AssemblyTitle("Cool Game Installer")]
class P { static void Main(string[] a) { var i = WindowsIdentity.GetCurrent();
  File.AppendAllText(@"C:\kidspc-adminask\ran.txt", i.Name + "|" + new WindowsPrincipal(i).IsInRole(WindowsBuiltInRole.Administrator) + "|" + string.Join(",", a) + "\r\n"); } }
'@ | Set-Content "$work\p.cs"
'<assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0"><trustInfo xmlns="urn:schemas-microsoft-com:asm.v3"><security><requestedPrivileges><requestedExecutionLevel level="requireAdministrator" uiAccess="false"/></requestedPrivileges></security></trustInfo></assembly>' | Set-Content "$work\p.manifest"
& $csc /nologo "/out:$tool" "/win32manifest:$work\p.manifest" "$work\p.cs" | Out-Host
"class S { static int Main() { try { System.Diagnostics.Process.Start(@`"$tool`", `"/quiet \`"two words\`"`"); return 0; } catch (System.ComponentModel.Win32Exception e) { return e.NativeErrorCode; } } }" | Set-Content "$work\s.cs"
& $csc /nologo "/out:$work\Launcher.exe" "$work\s.cs" | Out-Host
$pw = ConvertTo-SecureString "Admin-Ask-Test-9!" -AsPlainText -Force
New-LocalUser askkid -Password $pw | Out-Null
Add-LocalGroupMember -SID S-1-5-32-545 -Member askkid
$cred = [pscredential]::new("askkid", $pw)
function OpenGame { Start-Process "$work\Launcher.exe" -Credential $cred -LoadUserProfile -WorkingDirectory $work -PassThru }
function Ran { @(Get-Content "$work\ran.txt" -ErrorAction SilentlyContinue) }

# ---- the helper's part, as SYSTEM
dotnet publish "$root\windows\tests\AdminAsk\AdminAsk.csproj" -c Release -o "$work\test" -v q | Out-Host
function AsSystem($name, $arguments) {
  $a = New-ScheduledTaskAction -Execute "cmd.exe" -Argument "/c $work\test\AdminAsk.exe $arguments > $work\$name.log 2>&1"
  Register-ScheduledTask $name -Action $a -User SYSTEM -RunLevel Highest -Force | Out-Null
  Start-ScheduledTask $name
}
AsSystem "asks" "$hub dev-adam $env:USERNAME $work"
Check "the helper's part is up" (Until 30 { Test-Path "$work\ready" }) (Get-Content "$work\asks.log" -Raw -ErrorAction SilentlyContinue)

# ---- 1. asked, approved once
$p = OpenGame
$null = $p.Handle       # so its exit code can be read later
$req = Until 40 { Waiting | Select-Object -First 1 }
Check "Windows' password box became a request" ($req.kind -eq "admin") ($req | ConvertTo-Json)
Check "it names the program" ($req.detail -match "Cool Game Installer" -and $req.admin.path -eq $tool) ($req | ConvertTo-Json)
Check "with its options" ($req.admin.args -eq '/quiet "two words"') $req.admin.args
Check "and says nobody signed it" ($req.admin.publisher -eq "") $req.admin.publisher
Check "the box is gone from the screen" (Until 10 { -not (Get-Process consent -ErrorAction SilentlyContinue) })
$p.WaitForExit(20000) | Out-Null
Check "the program that asked hears 'cancelled', like after a No" ($p.ExitCode -eq 1223) $p.ExitCode
Check "nothing ran before the answer" ((Ran).Count -eq 0) (Ran)
Decide $req.id @{ approve = $true }
Until 20 { (Ran).Count -ge 1 } | Out-Null
Check "after the yes it runs as administrator, with its options" ((Ran).Count -eq 1 -and @(Ran)[0] -match "\|True\|/quiet,two words$") (Ran)

# ---- 2. asks again; a no
OpenGame | Out-Null
$req = Until 40 { Waiting | Select-Object -First 1 }
Check "once means once: it asks again" ($null -ne $req)
Decide $req.id @{ approve = $false }
Start-Sleep 5
Check "after a no it doesn't run" ((Ran).Count -eq 1) (Ran)

# ---- 3. the file is swapped between the question and the yes
Until 20 { try { Add-Content $tool "x" -ErrorAction Stop; $true } catch { $false } } | Out-Null      # another file now, so the no above doesn't count for it
OpenGame | Out-Null
$req = Until 40 { Waiting | Select-Object -First 1 }
# The request shows on the hub a moment before the box closes, and Windows holds the file open until then.
Check "the file is free to change once the box is gone" (Until 20 { try { Add-Content $tool "y" -ErrorAction Stop; $true } catch { $false } })
Decide $req.id @{ approve = $true }
$told = Until 20 { (Invoke-RestMethod "$hub/api/parent/feed?kid=adam" -WebSession $s).items | Where-Object text -match "the file changed since it asked" }
Check "a swapped file doesn't run, and the parents are told" ($told -and (Ran).Count -eq 1) (Ran)

# ---- 4. every time
OpenGame | Out-Null
$req = Until 40 { Waiting | Select-Object -First 1 }
Decide $req.id @{ approve = $true; always = $true }
Until 20 { (Ran).Count -ge 2 } | Out-Null
OpenGame | Out-Null
Until 40 { (Ran).Count -ge 3 } | Out-Null
Check "every time: the next one runs without asking" ((Ran).Count -eq 3 -and (Waiting).Count -eq 0) (Ran)

# ---- 5. the standard account itself gets administrator rights for one program, and stays a standard account
AsSystem "one" "start askkid $tool /kid"
Until 20 { (Ran).Count -ge 4 } | Out-Null
Check "a standard account's own program runs as administrator" (@(Ran)[-1] -match "\\askkid\|True\|/kid$") "$(Ran) $(Get-Content "$work\one.log" -Raw)"
Check "his account is still a standard one" (-not (Get-LocalGroupMember -SID S-1-5-32-544 | Where-Object Name -match "askkid"))

# ---- 6. a game's launcher that needs the rights at every start (Marvel Rivals): no box at all, and one yes lasts
$mr = "${env:ProgramFiles(x86)}\Steam\steamapps\common\MarvelRivals"
New-Item -ItemType Directory $mr -Force | Out-Null
@'
using System.IO; using System.Security.Principal;
class P { static void Main(string[] a) { var i = WindowsIdentity.GetCurrent(); var admin = new WindowsPrincipal(i).IsInRole(WindowsBuiltInRole.Administrator);
  File.AppendAllText(@"C:\kidspc-adminask\rivals.txt", admin + "|" + string.Join(",", a) + "\r\n"); System.Threading.Thread.Sleep(admin ? 8000 : 60000); } }
'@ | Set-Content "$work\m.cs"
& $csc /nologo "/out:$mr\MarvelRivals_Launcher.exe" "/win32manifest:$work\p.manifest" "$work\m.cs" | Out-Host
"class S { static int Main() { System.Environment.SetEnvironmentVariable(`"__COMPAT_LAYER`", `"RunAsInvoker`"); var i = new System.Diagnostics.ProcessStartInfo(@`"$mr\MarvelRivals_Launcher.exe`", `"-steam`"); i.UseShellExecute = false; System.Diagnostics.Process.Start(i); return 0; } }" | Set-Content "$work\t.cs"
& $csc /nologo "/out:$work\Steam2.exe" "$work\t.cs" | Out-Host
function OpenRivals { Start-Process "$work\Steam2.exe" -Credential $cred -LoadUserProfile -WorkingDirectory $work | Out-Null }
function AsAdmin { @(Get-Content "$work\rivals.txt" -ErrorAction SilentlyContinue | Where-Object { $_ -eq "True|-steam" }).Count }
OpenRivals
$req = Until 40 { Waiting | Select-Object -First 1 }
Check "the game's launcher became a request, without Windows' box" ($req.admin.own_game -eq 1 -and -not (Get-Process consent -ErrorAction SilentlyContinue)) ($req | ConvertTo-Json)
Check "the copy without the rights is gone" (-not (Get-Process MarvelRivals_Launcher -ErrorAction SilentlyContinue))
Decide $req.id @{ approve = $true }
Until 20 { (AsAdmin) -ge 1 } | Out-Null
Start-Sleep 4
Check "a plain yes starts it as administrator, and it is left running" ((AsAdmin) -eq 1 -and (Get-Process MarvelRivals_Launcher -ErrorAction SilentlyContinue)) (Get-Content "$work\rivals.txt" -Raw -ErrorAction SilentlyContinue)
Until 20 { -not (Get-Process MarvelRivals_Launcher -ErrorAction SilentlyContinue) } | Out-Null
OpenRivals
Until 30 { (AsAdmin) -ge 2 } | Out-Null
Check "the next start needs no answer" ((AsAdmin) -eq 2 -and (Waiting).Count -eq 0) (Get-Content "$work\rivals.txt" -Raw -ErrorAction SilentlyContinue)

# ---- 7. the Epic launcher asks at every start for an Easy Anti-Cheat that is installed already (Fall Guys, 2026-12-24)
$here = "0123456789abcdef0123456789abcdef"; $new = "fedcba9876543210fedcba9876543210"; $hash = "BD16CA4EF77F0A5E0E10700B7D6A363DA6CE1E65"
New-Item "HKLM:\SOFTWARE\WOW6432Node\EasyAntiCheat_EOS" -Force | Out-Null
New-ItemProperty "HKLM:\SOFTWARE\WOW6432Node\EasyAntiCheat_EOS" -Name ProductsInstalled -Value "$here;" -PropertyType String -Force | Out-Null
$items = "$env:ProgramData\Epic\EpicGamesLauncher\Data\Manifests"
New-Item -ItemType Directory $items -Force | Out-Null
function EpicGame($name, $id) {
  $dir = "$work\epic\$name"
  New-Item -ItemType Directory "$dir\EasyAntiCheat" -Force | Out-Null
  Copy-Item $tool "$dir\EasyAntiCheat\EasyAntiCheat_EOS_Setup.exe" -Force
  "{ `"title`": `"$name`", `"productid`": `"$id`" }" | Set-Content "$dir\EasyAntiCheat\Settings.json"
  "class S { static int Main() { try { System.Diagnostics.Process.Start(@`"$dir\EasyAntiCheat\EasyAntiCheat_EOS_Setup.exe`", `"install $id`"); return 0; } catch (System.ComponentModel.Win32Exception e) { return e.NativeErrorCode; } } }" | Set-Content "$work\e.cs"
  & $csc /nologo "/out:$work\Start$name.exe" "$work\e.cs" | Out-Host
  $dir
}
function Item($name, $dir) { [ordered]@{ AppName = $name; DisplayName = "$name é"; InstallLocation = $dir; InstallSize = 1; bIsIncompleteInstall = $false; PrereqSHA1Hash = $hash; LastPrereqSucceededSHA1Hash = "" } | ConvertTo-Json | Set-Content "$items\$name.item" -Encoding UTF8 }
function OpenEpic($name) { Start-Process "$work\Start$name.exe" -Credential $cred -LoadUserProfile -WorkingDirectory $work | Out-Null }
$ran = (Ran).Count
$known = EpicGame "Known" $here; Item "Known" $known
$fresh = EpicGame "Fresh" $new; Item "Fresh" $fresh
OpenEpic "Known"
$note = Until 40 { $i = Get-Content "$items\Known.item" -Raw -Encoding UTF8 | ConvertFrom-Json; if ($i.LastPrereqSucceededSHA1Hash) { $i } }
Check "Epic's launcher is told that the game's anti-cheat is installed" ($note.LastPrereqSucceededSHA1Hash -eq $hash -and $note.DisplayName -eq "Known é" -and $note.InstallSize -eq 1) (Get-Content "$items\Known.item" -Raw)
Check "nobody is asked for that, nothing runs, and the box is gone" ((Waiting).Count -eq 0 -and (Ran).Count -eq $ran -and (Until 10 { -not (Get-Process consent -ErrorAction SilentlyContinue) })) (Waiting | ConvertTo-Json)
OpenEpic "Fresh"
$req = Until 40 { Waiting | Select-Object -First 1 }
Check "an anti-cheat that isn't installed yet is still the parents' question" ($req.admin.args -eq "install $new" -and (Get-Content "$items\Fresh.item" -Raw | ConvertFrom-Json).LastPrereqSucceededSHA1Hash -eq "") ($req | ConvertTo-Json)
Decide $req.id @{ approve = $false }
# the new launcher's records: a log in the account's own folder, the last line of a game counts
$v2 = "$env:LOCALAPPDATA\com.epicgames.eglv2"; $v2exe = "$env:LOCALAPPDATA\Epic Games\Launcher"
New-Item -ItemType Directory $v2, $v2exe -Force | Out-Null
Copy-Item $tool "$v2exe\EpicGamesLauncher.exe" -Force
$line = [ordered]@{ installationId = "AB12"; complete = $true; dir = $known; namespace = "ns"; itemId = "it"; artifactId = "Known"; prereqSha1Hash = $hash.ToLower()
  prereqPath = "EasyAntiCheat/EasyAntiCheat_EOS_Setup.exe"; prereqArgs = "install $here"; sidecar = @{ revision = 0 }; writtenAt = "2026-12-18T19:49:26Z" } | ConvertTo-Json -Compress
[IO.File]::WriteAllText("$v2\installations.jsonl", "{`"version`":1}`n$line")       # no newline at the end
OpenEpic "Known"
$note = Until 40 { $l = @(Get-Content "$v2\installations.jsonl"); if ($l.Count -gt 2) { $l[-1] | ConvertFrom-Json } }
Check "the same for Epic's new launcher" ($note.lastPrereqSucceededSha1Hash -eq $hash.ToLower() -and $note.dir -eq $known -and $note.sidecar.revision -eq 0 -and @(Get-Content "$v2\installations.jsonl")[1] -eq $line) (Get-Content "$v2\installations.jsonl" -Raw)

New-Item "$work\stop" -ItemType File | Out-Null
Start-Sleep 3
Write-Host "--- the helper's log"; Get-Content "$work\asks.log"
$hubProc | Stop-Process -Force -ErrorAction SilentlyContinue
if ($fail) { Get-Content "$work\hub.err.log" -Tail 20; Write-Host "$fail check(s) failed" -ForegroundColor Red; exit 1 }
Write-Host "Administrator requests: all checks passed" -ForegroundColor Green
