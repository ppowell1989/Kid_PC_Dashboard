<#
  "Finish my game" over a full-screen game: the card must go away when he clicks it, and with F9. A window that covers the
  screen stands in for the game. Shooters pull the mouse back to the middle all the time, so the click is also tried with
  the mouse moved away before the button comes up (reported from Fortnite, 2026-12-27: the card stayed after a click).
    .\windows\tests\TimeCard.ps1 -BuildDir windows\publish\win-x64
#>
param([Parameter(Mandatory)] [string] $BuildDir)
$ErrorActionPreference = "Stop"
$exe = (Resolve-Path "$BuildDir\Shell\KidsPcShell.exe").Path
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type -Namespace Card -Name Win -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] public static extern System.IntPtr FindWindow(string cls, string title);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint f, int x, int y, uint d, System.UIntPtr e);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, System.IntPtr extra);
'@
$b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
function Wait([double] $s) { $end = (Get-Date).AddSeconds($s); while ((Get-Date) -lt $end) { [System.Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 20 } }
function Card { [Card.Win]::FindWindow([NullString]::Value, "Time warning") }
$fail = 0
foreach ($how in "click", "click with the mouse pulled away", "F9") {
  $p = Start-Process $exe -ArgumentList "--demo", "time-up" -PassThru
  for ($i = 0; $i -lt 60 -and (Card) -eq [IntPtr]::Zero; $i++) { Wait 0.5 }
  $game = New-Object System.Windows.Forms.Form -Property @{ FormBorderStyle = "None"; StartPosition = "Manual"; Bounds = $b; BackColor = "DarkGreen"; Text = "Game" }
  $game.Show(); [void] [Card.Win]::SetForegroundWindow($game.Handle); Wait 2
  $h = Card
  if ($h -eq [IntPtr]::Zero) { Write-Host "FAIL  ${how}: no card came up" -ForegroundColor Red; $fail++ }
  else {
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($h)
    $isButton = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
    $r = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $isButton).Current.BoundingRectangle
    if ($how -eq "F9") { [Card.Win]::keybd_event(0x78, 0, 0, [IntPtr]::Zero); Wait 0.05; [Card.Win]::keybd_event(0x78, 0, 2, [IntPtr]::Zero) }
    else {
      [void] [Card.Win]::SetCursorPos($r.X + $r.Width / 2, $r.Y + $r.Height / 2); Wait 0.2
      [Card.Win]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); Wait 0.05
      if ($how -ne "click") { [void] [Card.Win]::SetCursorPos($b.Width / 2, $b.Height / 2); Wait 0.05 }
      [Card.Win]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
    }
    $t = Get-Date
    $seen = $t   # the short "Your game stays open" follows the first card: gone means nothing for 2 seconds
    while (((Get-Date) - $seen).TotalSeconds -lt 2 -and ((Get-Date) - $t).TotalSeconds -lt 20) { if ((Card) -ne [IntPtr]::Zero) { $seen = Get-Date }; Wait 0.1 }
    $took = [math]::Round(($seen - $t).TotalSeconds, 1)
    $front = [Card.Win]::GetForegroundWindow() -eq $game.Handle
    if ($took -ge 1 -and $took -le 5 -and $front) { Write-Host "PASS  ${how}: the answer showed, and nothing is on the game after $took s" -ForegroundColor Green }
    else { Write-Host "FAIL  ${how}: something was up for $took s (1 to 5 expected), game still in front: $front" -ForegroundColor Red; $fail++ }
  }
  $game.Close(); Stop-Process $p -Force; Wait 1
}
Get-Content "$env:LOCALAPPDATA\KidsPc\shell.log" -Tail 12 -ErrorAction SilentlyContinue
if ($fail) { exit 1 }
