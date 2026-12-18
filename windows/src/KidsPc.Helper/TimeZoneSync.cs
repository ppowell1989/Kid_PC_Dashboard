using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// Keeps the PC's time zone on the family's, as the hub names it. The hub decides when "today" starts and when
/// bedtime is, so a PC left on Windows' default (Pacific) showed 8:07 while the house was at 11:07 and the lock
/// came at a time the clock on his screen didn't explain. Windows' automatic time zone is turned off once we set
/// it, so location guesses (or a VM's host) can't move it back. Needs the helper's admin rights.
/// </summary>
public sealed class TimeZoneSync(EventQueue events, ILogger<TimeZoneSync> log)
{
    private string _tried = "";
    private DateTimeOffset _clockSetAt = DateTimeOffset.MinValue;
    private bool _w32Fixed;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime { public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetSystemTime(ref SystemTime st);

    /// <summary>
    /// Keeps the PC's clock on the hub's (the hub's answer carries the time in its Date header). Both real PCs came
    /// out of the box with the firmware clock 15 hours fast; Windows' own time sync won't move a clock more than
    /// 15 hours on a PC that isn't in a domain, so they stayed wrong: wrong "today", wrong activity times.
    /// Over 2 minutes off: set it from the hub at once, and let Windows' time sync correct any size of gap from then on.
    /// </summary>
    public void CheckClock(DateTimeOffset? hubTime, TimeSpan roundTrip)
    {
        if (hubTime is not { } hub) return;
        FixWindowsTimeSync();
        var hubNow = hub.UtcDateTime + roundTrip / 2 + TimeSpan.FromMilliseconds(500);   // the header is whole seconds
        var off = DateTime.UtcNow - hubNow;
        if (Math.Abs(off.TotalMinutes) < 2) return;
        if (DateTimeOffset.UtcNow - _clockSetAt < TimeSpan.FromMinutes(10) && _clockSetAt != DateTimeOffset.MinValue) return;   // one try per 10 min
        var st = new SystemTime
        {
            Year = (ushort)hubNow.Year, Month = (ushort)hubNow.Month, Day = (ushort)hubNow.Day, DayOfWeek = (ushort)hubNow.DayOfWeek,
            Hour = (ushort)hubNow.Hour, Minute = (ushort)hubNow.Minute, Second = (ushort)hubNow.Second, Milliseconds = (ushort)hubNow.Millisecond,
        };
        if (!SetSystemTime(ref st))
        {
            log.LogWarning("could not set the clock (it is {Off} off): error {Err}", off, Marshal.GetLastWin32Error());
            _clockSetAt = DateTimeOffset.UtcNow;
            return;
        }
        _clockSetAt = DateTimeOffset.UtcNow;
        var words = $"{Math.Abs(off.TotalHours):0.#} hours {(off > TimeSpan.Zero ? "fast" : "slow")}";
        if (Math.Abs(off.TotalHours) < 1) words = $"{Math.Abs(off.TotalMinutes):0} minutes {(off > TimeSpan.Zero ? "fast" : "slow")}";
        log.LogWarning("clock was {Words}; set from the home server", words);
        events.Add("clock_fixed", $"The PC's clock was {words}; set it from the home server");
    }

    /// <summary>Windows' time service: allow corrections of any size and sync now and then (once per helper start).</summary>
    private void FixWindowsTimeSync()
    {
        if (_w32Fixed) return;
        _w32Fixed = true;
        try
        {
            using (var k = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\W32Time\Config"))
            {
                k.SetValue("MaxPosPhaseCorrection", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
                k.SetValue("MaxNegPhaseCorrection", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
            }
            using (var svc = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\W32Time", writable: true))
                svc?.SetValue("Start", 2, RegistryValueKind.DWord);   // automatic
            foreach (var (exe, args) in new[] { ("sc.exe", "start w32time"), ("w32tm.exe", "/config /update"), ("w32tm.exe", "/resync /nowait") })
            {
                using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true });
                p?.WaitForExit(15_000);
            }
        }
        catch (Exception ex) { log.LogWarning("could not set up Windows time sync: {Msg}", ex.Message); }
    }

    public void Apply(string? iana)
    {
        if (string.IsNullOrWhiteSpace(iana)) return;
        if (!TimeZoneInfo.TryConvertIanaIdToWindowsId(iana, out var windowsId))
        {
            if (_tried != iana) log.LogWarning("hub time zone {Tz} has no Windows equivalent", iana);
            _tried = iana;
            return;
        }
        TimeZoneInfo.ClearCachedData();
        if (string.Equals(TimeZoneInfo.Local.Id, windowsId, StringComparison.OrdinalIgnoreCase)) { _tried = ""; return; }
        if (_tried == iana) return;   // one attempt per hub value; a failure is logged once, not every minute
        _tried = iana;
        try
        {
            var was = TimeZoneInfo.Local.Id;
            using (var svc = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\tzautoupdate", writable: true))
                svc?.SetValue("Start", 4, RegistryValueKind.DWord);   // 4 = disabled: "Set time zone automatically" off
            using var p = Process.Start(new ProcessStartInfo("tzutil.exe", $"/s \"{windowsId}\"") { UseShellExecute = false, CreateNoWindow = true })!;
            p.WaitForExit(10_000);
            TimeZoneInfo.ClearCachedData();
            if (p.ExitCode != 0) throw new InvalidOperationException($"tzutil exited {p.ExitCode}");
            log.LogInformation("time zone set to {Tz} (was {Was})", windowsId, was);
            events.Add("timezone_set", $"{windowsId} (was {was})");
        }
        catch (Exception ex)
        {
            log.LogWarning("could not set the time zone to {Tz}: {Msg}", windowsId, ex.Message);
        }
    }
}
