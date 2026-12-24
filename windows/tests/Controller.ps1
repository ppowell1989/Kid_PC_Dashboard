<#
  Drives the kid screen the way a Steam Controller does (Steam turns its buttons into arrow keys, Enter and Esc) and
  checks what the ring lands on. Real key presses on a real Windows desktop; the shell runs in demo mode, so nothing
  launches. The shell writes what is picked to picked.txt (MainWindow.Controller.cs, TellTest).
    .\windows\tests\Controller.ps1 -BuildDir windows\publish\win-x64 -Out shots
#>
param([Parameter(Mandatory)] [string] $BuildDir, [string] $Out = "controller-shots")
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path
$env:KIDSPC_DEMO_OUT = $Out
$exe = (Resolve-Path "$BuildDir\Shell\KidsPcShell.exe").Path
try { Set-DisplayResolution -Width 1920 -Height 1080 -Force | Out-Null } catch { Write-Host "Could not change the resolution: $_" }
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type -Namespace Pad -Name Keys -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, System.IntPtr extra);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint f, int x, int y, uint d, System.UIntPtr e);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] public static extern System.IntPtr FindWindow(string cls, string title);
'@
$bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
[System.Windows.Forms.Cursor]::Position = New-Object System.Drawing.Point(($bounds.Width - 2), ($bounds.Height - 2))
$vk = @{ up = 0x26; down = 0x28; left = 0x25; right = 0x27; A = 0x0D; B = 0x1B; shift = 0x10 }

function Press([string] $key) {
  $arrow = if ($key -in "up", "down", "left", "right") { 1 } else { 0 }   # arrows are "extended" keys
  [Pad.Keys]::keybd_event($vk[$key], 0, $arrow, [IntPtr]::Zero); Start-Sleep -Milliseconds 40
  [Pad.Keys]::keybd_event($vk[$key], 0, $arrow -bor 2, [IntPtr]::Zero); Start-Sleep -Milliseconds 450
}
function Shot([string] $name) {
  $bmp = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
  $bmp.Save("$Out\pad-$name.png", [System.Drawing.Imaging.ImageFormat]::Png)
  $g.Dispose(); $bmp.Dispose()
}

# Windows' dotted keyboard outline once stood around the whole list of games. Its left edge would run down the strip left
# of the tiles, where nothing else is dark.
# This brings it up in a build that has it (seen on Adam's PC): click a friend's card, use a key, go to a program and back.
function ComeBack {
  $front = [Pad.Keys]::GetForegroundWindow()
  $corner = [System.Windows.Forms.Cursor]::Position
  [System.Windows.Forms.Cursor]::Position = New-Object System.Drawing.Point(230, 345); Start-Sleep -Milliseconds 200
  [Pad.Keys]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); [Pad.Keys]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 300
  [System.Windows.Forms.Cursor]::Position = $corner; Start-Sleep -Milliseconds 200
  Press "shift"
  $f = New-Object System.Windows.Forms.Form; $f.Show(); [void] [Pad.Keys]::SetForegroundWindow($f.Handle)
  [System.Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 400
  [void] [Pad.Keys]::SetForegroundWindow($front); $f.Close(); [System.Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 500
}
function DottedLine {
  $bmp = New-Object System.Drawing.Bitmap 28, 500
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen(24, 350, 0, 0, $bmp.Size)
  $dark = 0
  for ($x = 0; $x -lt $bmp.Width; $x++) { for ($y = 0; $y -lt $bmp.Height; $y++) { if ($bmp.GetPixel($x, $y).GetBrightness() -lt 0.5) { $dark++ } } }
  $g.Dispose(); $bmp.Dispose()
  return $dark -gt 20
}

# scene, then steps: a button to press, or "=text" for what the ring must be on, or "#name" for a picture, "comeback" (from a program), or "!" for no dotted line.
$runs = @(
  @("home", "down", "#home", "=Button", "right", "#home-right", "up", "#home-up", "down", "down", "#home-down", "down", "down", "down", "down", "=Steam", "#bar", "left", "left", "left", "=Home", "right", "right", "right", "right", "right", "right", "right", "right", "=Stores", "A", "=Button", "#stores", "B", "=Stores", "up", "#bar-up"),
  @("home", "down", "up", "up", "up", "#top", "A", "#top-pressed"),
  @("home", "down", "comeback", "!", "#came-back", "down", "=Button", "!", "#came-back-down"),
  @("power", "down", "=Never mind", "up", "=Sign out", "#power", "B", "down", "#power-closed", "=Button"),
  @("stuck", "down", "=StuckBack", "up", "=Close", "#stuck"),
  @("ask", "down", "#ask", "=Button", "B", "#ask-closed"),
  @("themes", "down", "=Done", "down", "#themes", "right", "A", "#themes-picked"),
  @("chat", "up", "#chat", "=Button", "B", "#chat-closed"),
  @("sound", "down", "#sound", "=Button", "right", "=Slider", "right", "#sound-louder"),
  @("lock-ask", "down", "=Ask for 15", "right", "=Ask for 30", "down", "#lock", "=Button"),
  @("call", "down", "up", "up", "up", "up", "#call"),
  @("catalogue", "down", "#catalogue", "down", "down", "down", "down", "#catalogue-down", "=Button", "B", "#catalogue-back"),
  @("tour", "right", "=TourStart", "#tour", "right", "=TourStart", "A", "left", "=TourPrev", "left", "=TourPrev", "right", "=TourGo", "#tour-1", "A", "A", "=TourGo", "#tour-3", "B", "#tour-back"),
  @("tour", "A", "A", "#tour-a"),
  @("tour-keys", "down", "=TourKeysPlay", "#tour-keys")
)
$fail = 0; $n = 0
foreach ($run in $runs) {
  $n++
  $scene = $run[0]
  Remove-Item "$Out\picked.txt" -ErrorAction SilentlyContinue
  $p = Start-Process $exe -ArgumentList "--demo", $scene, "--theme", "clean" -PassThru
  Start-Sleep 7
  [void] [Pad.Keys]::SetForegroundWindow([Pad.Keys]::FindWindow([NullString]::Value, "Home"))   # the kid screen itself, not a list floating over it
  Start-Sleep -Milliseconds 300
  $trail = @()
  foreach ($step in $run[1..($run.Count - 1)]) {
    if ($step.StartsWith("#")) { Shot $step.Substring(1); continue }
    if ($step -eq "comeback") { ComeBack; continue }
    if ($step -eq "!") { if (DottedLine) { Write-Host "FAIL  ${scene}: a dotted line around the games" -ForegroundColor Red; Shot "dotted"; $fail++ } else { Write-Host "PASS  ${scene}: no dotted line" -ForegroundColor Green }; continue }
    $on = if (Test-Path "$Out\picked.txt") { (Get-Content "$Out\picked.txt" -Raw).Trim() } else { "(nothing)" }
    if ($step.StartsWith("=")) {
      if ($on -like "*$($step.Substring(1))*") { Write-Host "PASS  ${scene}: on $on" -ForegroundColor Green }
      else { Write-Host "FAIL  ${scene}: wanted '$($step.Substring(1))', the ring is on '$on'" -ForegroundColor Red; $fail++ }
      continue
    }
    Press $step
    $on = if (Test-Path "$Out\picked.txt") { (Get-Content "$Out\picked.txt" -Raw).Trim() } else { "(nothing)" }
    $trail += "$step -> $on"
  }
  Write-Host "$scene`n  $($trail -join "`n  ")"
  if ($p.HasExited) { Write-Host "FAIL  ${scene}: the shell exited with code $($p.ExitCode)" -ForegroundColor Red; $fail++ } else { Stop-Process $p -Force }
  Start-Sleep -Milliseconds 500
}
$log = "$env:LOCALAPPDATA\KidsPc\shell.log"
if ((Test-Path $log) -and (Select-String -Path $log -Pattern "Exception" -Quiet)) { Get-Content $log -Tail 40; Write-Host "FAIL  the shell logged an error" -ForegroundColor Red; $fail++ }
Remove-Item "$Out\picked.txt" -ErrorAction SilentlyContinue
if ($fail) { Write-Host "$fail check(s) failed" -ForegroundColor Red; exit 1 }
Write-Host "Every controller check passed" -ForegroundColor Green
