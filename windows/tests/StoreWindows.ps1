<#
  Store windows on the kid's screen, tried on real windows: a stand-in "EpicGamesLauncher.exe" with one window, and the
  built shell's own StrayWindows code. Adam's PC, 2026-12-21: Epic, opened by hand, was hidden while games installed and
  opening it again did not bring it back.
    .\windows\tests\StoreWindows.ps1 -BuildDir windows\publish\win-x64
#>
param([Parameter(Mandatory)] [string] $BuildDir)
$ErrorActionPreference = "Stop"
$fail = 0
function Check($name, $cond) {
  if ($cond) { Write-Host "PASS  $name" -ForegroundColor Green } else { Write-Host "FAIL  $name" -ForegroundColor Red; $script:fail++ }
}
$work = Join-Path ($env:RUNNER_TEMP ?? $env:TEMP) "kidspc-stores"
New-Item -ItemType Directory -Force $work | Out-Null
$fake = Join-Path $work "EpicGamesLauncher.exe"
@'
using System; using System.Windows.Forms;
static class P { [STAThread] static void Main() { Application.Run(new Form { Text = "Epic Games Launcher", Width = 600, Height = 400 }); } }
'@ | Set-Content "$work\fake.cs"
& "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe "/out:$fake" /r:System.Windows.Forms.dll "$work\fake.cs"
if ($LASTEXITCODE -ne 0) { throw "could not build the stand-in launcher" }

Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
Add-Type -Namespace T -Name W -MemberDefinition '[DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);'
$asm = [Reflection.Assembly]::LoadFrom((Resolve-Path "$BuildDir\Shell\KidsPcShell.dll").Path)
$stray = $asm.GetType("KidsPc.Shell.StrayWindows")
function Call($name, $arg) {
  $m = $stray.GetMethod($name)
  if ($null -eq $arg) { return $m.Invoke($null, @()) }
  $a = [object[]]::new(1); $a[0] = $arg
  return $m.Invoke($null, $a)
}
function StartFake {
  $p = Start-Process $fake -PassThru
  for ($i = 0; $i -lt 40 -and $p.MainWindowHandle -eq 0; $i++) { Start-Sleep -Milliseconds 250; $p.Refresh() }
  if ($p.MainWindowHandle -eq 0) { throw "the stand-in launcher showed no window" }
  return $p
}
$none = [string[]]@(); $epic = [string[]]@("epic")
$opened = $stray.GetField("OpenedAt", [Reflection.BindingFlags]"NonPublic,Static").GetValue($null)

try {
  $p = StartFake; $h = $p.MainWindowHandle
  Call "Tidy" $none | Out-Null
  Check "a store window nobody opened is hidden while games install" (-not [T.W]::IsWindowVisible($h))
  Call "Opened" "epic"; Call "ShowAgain" $epic | Out-Null
  Check "opening the store brings its hidden window back" ([T.W]::IsWindowVisible($h))
  Call "Tidy" $none | Out-Null
  Check "an opened store stays up while games install" ([T.W]::IsWindowVisible($h))
  $opened.Clear()   # as if the few minutes after opening are over, and the kid screen itself restarted
  Call "Tidy" $none | Out-Null
  Check "it still stays up later, and after the kid screen restarts" ([T.W]::IsWindowVisible($h))
  Check "the store counts as on screen" (Call "OnScreen" "epic")
  $p.Kill(); $p.WaitForExit()
  $p = StartFake; $h = $p.MainWindowHandle
  Call "Tidy" $none | Out-Null
  Check "once closed, a window it opens by itself is hidden again" (-not [T.W]::IsWindowVisible($h))
  Check "a hidden store does not count as on screen" (-not (Call "OnScreen" "epic"))
} finally { Get-Process EpicGamesLauncher -ErrorAction SilentlyContinue | Where-Object Path -eq $fake | Stop-Process -Force }

# Minecraft: Java Edition as "ready to play": the launcher shows Play before the game itself is downloaded (2026-12-24).
$mc = [Reflection.Assembly]::LoadFrom((Resolve-Path "$BuildDir\Shell\KidsPc.Shared.dll").Path).GetType("KidsPc.Shared.Minecraft").GetMethod("JavaReady")
$dir = Join-Path $work "dotminecraft"; Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue
function Ready { $a = [object[]]::new(1); $a[0] = $dir.PSObject.BaseObject; $mc.Invoke($null, $a) }
New-Item -ItemType Directory -Force "$dir\versions\26.4.1" | Out-Null
Check "Java Edition: not ready when the launcher knows no version" (-not (Ready))
Set-Content "$dir\versions\26.4.1\26.4.1.json" "{}"
Set-Content "$dir\launcher_entitlements_microsoft_store.json" '{"data":{"1":"{\"items\":[{\"name\" : \"game_minecraft_bedrock\"}]}"}}'
Check "Java Edition: not ready for an account that only owns Bedrock" (-not (Ready))
Set-Content "$dir\launcher_entitlements_microsoft_store.json" '{"data":{"1":"{\"items\":[{\"name\" : \"game_minecraft\"}]}"}}'
Check "Java Edition: ready when the launcher shows Play for an account that owns it" (Ready)
Remove-Item "$dir\launcher_entitlements_microsoft_store.json"; Set-Content "$dir\versions\26.4.1\26.4.1.jar" "x"
Check "Java Edition: ready once it is downloaded" (Ready)
if ($fail) { exit 1 }
Write-Host "All checks passed" -ForegroundColor Green
