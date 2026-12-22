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
$req = Until 40 { Waiting | Select-Object -First 1 }
Check "Windows' password box became a request" ($req.kind -eq "admin") ($req | ConvertTo-Json)
Check "it names the program" ($req.detail -match "Cool Game Installer" -and $req.admin.path -eq $tool) ($req | ConvertTo-Json)
Check "with its options" ($req.admin.args -eq '/quiet "two words"') $req.admin.args
Check "and says nobody signed it" ($req.admin.publisher -eq "") $req.admin.publisher
Check "the box is gone from the screen" (Until 10 { -not (Get-Process consent -ErrorAction SilentlyContinue) })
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

New-Item "$work\stop" -ItemType File | Out-Null
Start-Sleep 3
Write-Host "--- the helper's log"; Get-Content "$work\asks.log"
$hubProc | Stop-Process -Force -ErrorAction SilentlyContinue
if ($fail) { Get-Content "$work\hub.err.log" -Tail 20; Write-Host "$fail check(s) failed" -ForegroundColor Red; exit 1 }
Write-Host "Administrator requests: all checks passed" -ForegroundColor Green
