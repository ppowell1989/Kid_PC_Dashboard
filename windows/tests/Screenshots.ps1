<#
  Takes a real screenshot of every screen of the kid shell, on a real Windows desktop.
  The shell runs in demo mode (canned data, no hub or helper needed, nothing launches).
  Used by CI; also runnable by hand:
    .\windows\tests\Screenshots.ps1 -BuildDir windows\publish\win-x64 -Out shots
#>
param([Parameter(Mandatory)] [string] $BuildDir, [string] $Out = "shots", [int] $Width = 1920, [int] $Height = 1080)
$ErrorActionPreference = "Stop"
# Every screen in the default look, then a few screens in each of the other themes. "theme/scene"; no theme = court.
$shots = "home", "catalogue", "search", "ask", "ask-short", "chat", "chat-friend", "chat-group", "chat-ask-group", "voice", "calling", "friends", "call", "family", "new-message", "warning", "time-card", "time-up", "time-finish", "asked", "lock-ask", "lock", "themes", "power", "stores", "stuck", "sound", "site-ask", "site-open",
         "tour", "tour-games", "tour-family", "tour-time", "tour-points", "tour-more", "tour-chat", "tour-web", "tour-themes", "tour-bar", "tour-keys", "tour-picks", "tour-plain",
         "blocks/tour", "blocks/tour-games", "royale/tour-time", "speedway/tour-more", "retro/tour-games", "retro/tour-keys", "retro/tour-picks", "blocks/tour-keys",
         "clean/home", "clean/catalogue", "clean/lock",
         "blocks/home", "blocks/new-message", "blocks/asked", "blocks/catalogue", "blocks/ask", "blocks/voice", "blocks/friends", "blocks/call", "blocks/family", "blocks/themes", "blocks/power", "blocks/stores", "blocks/stuck", "blocks/site-ask", "retro/site-ask",
         "royale/home", "royale/catalogue", "royale/chat", "royale/chat-friend", "royale/chat-group", "royale/chat-ask-group", "royale/lock", "royale/stores", "royale/sound",
         "speedway/home", "speedway/tour-chat", "speedway/new-message", "speedway/catalogue", "speedway/warning", "blocks/time-card", "royale/time-card", "speedway/time-card", "retro/time-card", "speedway/stores", "speedway/sound",
         "retro/home", "retro/tour-chat", "retro/catalogue", "retro/voice", "retro/friends", "retro/call", "retro/lock", "retro/power", "retro/stores", "retro/stuck"
# Every Battle.net and Epic game's real art, when the art data file is there (hub/tests/art_demo.py, see build.yml).
if ($env:KIDSPC_DEMO_ART -and (Test-Path $env:KIDSPC_DEMO_ART)) { $shots += "art", "art-catalogue" }
New-Item -ItemType Directory -Force $Out | Out-Null
$exe = (Resolve-Path "$BuildDir\Shell\KidsPcShell.exe").Path
$env:KIDSPC_DEMO_OUT = (Resolve-Path $Out).Path

# CI runners start at 1024x768. The kids' monitors are 1080p, so look at the design at that size.
try { Set-DisplayResolution -Width $Width -Height $Height -Force | Out-Null } catch { Write-Host "Could not change the resolution: $_" }
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
Write-Host "Screen is $($bounds.Width)x$($bounds.Height)"

[System.Windows.Forms.Cursor]::Position = New-Object System.Drawing.Point(($bounds.Width - 2), ($bounds.Height - 2))   # off the tiles, so nothing is caught mid-hover

$fail = 0
foreach ($shot in $shots) {
  $theme, $scene = if ($shot -match "/") { $shot -split "/" } else { "court", $shot }
  $name = if ($theme -eq "court") { $scene } else { "$theme-$scene" }
  Remove-Item "$Out\voice-page.txt" -ErrorAction SilentlyContinue
  $p = Start-Process $exe -ArgumentList "--demo", $scene, "--theme", $theme -PassThru
  Start-Sleep 9     # window up, game art downloaded
  if ($scene -in "voice", "family", "calling") {
    # The voice room is a WebView2 page. Its first start on a fresh machine is slow, so wait until the shell
    # reports that the page has loaded (it writes voice-page.txt in demo runs).
    for ($i = 0; $i -lt 40 -and -not (Test-Path "$Out\voice-page.txt"); $i++) { Start-Sleep 1 }
    if (Test-Path "$Out\voice-page.txt") { Write-Host "voice page: $(Get-Content "$Out\voice-page.txt" -Raw)" } else { Write-Host "voice page: nothing reported after 49 s" }
    Start-Sleep 2
  }
  if ($p.HasExited) { Write-Host "FAIL  ${name}: the shell exited with code $($p.ExitCode)" -ForegroundColor Red; $fail++; continue }
  $bmp = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
  $bmp.Save((Join-Path $Out "$name.png"), [System.Drawing.Imaging.ImageFormat]::Png)
  $g.Dispose(); $bmp.Dispose()
  Write-Host "PASS  $name" -ForegroundColor Green
  Stop-Process $p -Force
  Start-Sleep 1
}
Remove-Item "$Out\voice-page.txt", "$Out\voice-page.png" -ErrorAction SilentlyContinue
if ($fail) { Write-Host "$fail scene(s) failed" -ForegroundColor Red; exit 1 }
