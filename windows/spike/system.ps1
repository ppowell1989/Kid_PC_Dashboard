# As SYSTEM: 1) an elevated start as the kid, 2) read what consent.exe is asking about.
Start-Transcript C:\spike\system.log
Add-Type -Path C:\spike\ElevatedStart.cs -CompilerOptions '/nullable:enable' -IgnoreWarnings
Add-Type 'using System;using System.Runtime.InteropServices;public static class M{[DllImport("kernel32")]public static extern uint WTSGetActiveConsoleSessionId();[DllImport("kernel32",SetLastError=true)]public static extern IntPtr OpenProcess(uint a,bool i,int p);[DllImport("kernel32",SetLastError=true)]public static extern bool ReadProcessMemory(IntPtr h,IntPtr a,byte[] b,IntPtr n,out IntPtr r);}'
"me: $(whoami)"
$sess = [M]::WTSGetActiveConsoleSessionId(); "console session $sess"; query session
$sid = (Get-Process -Name Runner.Worker,Runner.Listener -ErrorAction SilentlyContinue | Select -First 1).SessionId; "runner session $sid"
foreach ($s in @($sess,$sid) | Select -Unique) {
  try { $p = [KidsPc.Helper.ElevatedStart]::Start([uint32]$s, "spikekid", "$env:SystemRoot\System32\cmd.exe", "/c whoami /all > C:\spike\who$s.txt 2>&1", "C:\spike"); "started $p in $s" } catch { "elevated start in ${s}: $_" }
}
Start-Sleep 5; Get-Content C:\spike\who*.txt
"ready" | Set-Content C:\spike\ready
for ($i=0; $i -lt 120; $i++) {
  $c = Get-CimInstance Win32_Process -Filter "Name='consent.exe'" | Select -First 1
  if ($c) { break }; Start-Sleep -Milliseconds 500 }
if (-not $c) { "NO consent.exe seen" } else {
  "consent: session $($c.SessionId) cmd: $($c.CommandLine)"
  $a = $c.CommandLine.Trim() -split '\s+'
  $n = [int]$a[-2]; $addr = [IntPtr][Convert]::ToInt64($a[-1],16); $h = [M]::OpenProcess(0x410,$false,[int]$a[-3])
  "handle $h err $([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
  $b = [byte[]]::new($n); $r=[IntPtr]::Zero
  "read $([M]::ReadProcessMemory($h,$addr,$b,[IntPtr]$n,[ref]$r)) $r"
  $b | Format-Hex | Out-String -Width 200
  Stop-Process -Id $c.ProcessId -Force; "killed consent"
}
Stop-Transcript
"done" | Set-Content C:\spike\done
