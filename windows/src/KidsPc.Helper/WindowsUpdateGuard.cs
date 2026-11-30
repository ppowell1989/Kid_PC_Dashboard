using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// Keeps Windows Update from restarting the PC in the middle of a game, and tells the parents when an update is
/// waiting for a restart (so it happens when they choose, not mid-match):
///  - "active hours" 7 AM to 1 AM (the longest Windows allows, 18 hours), during which Windows doesn't restart by itself;
///  - no automatic restart while someone is signed in (honoured by Pro editions; Home may ignore it, hence the hours too);
///  - a line in the activity feed, once a day, while a restart is pending.
/// Machine-wide settings, written as SYSTEM. A parent's own Windows Update choices still work.
/// </summary>
public static class WindowsUpdateGuard
{
    private const string Policy = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private const string Au = Policy + @"\AU";
    private const string Ux = @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings";
    private const string Pending = @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired";

    private static DateTime _setAt = DateTime.MinValue;
    private static DateTime _toldOn = DateTime.MinValue;

    public static void Tick(EventQueue events, ILogger log)
    {
        if (DateTime.Now - _setAt > TimeSpan.FromHours(1))
        {
            _setAt = DateTime.Now;
            try
            {
                using (var p = Registry.LocalMachine.CreateSubKey(Policy))
                {
                    p.SetValue("SetActiveHours", 1, RegistryValueKind.DWord);
                    p.SetValue("ActiveHoursStart", 7, RegistryValueKind.DWord);
                    p.SetValue("ActiveHoursEnd", 1, RegistryValueKind.DWord);
                }
                using (var au = Registry.LocalMachine.CreateSubKey(Au))
                    au.SetValue("NoAutoRebootWithLoggedOnUsers", 1, RegistryValueKind.DWord);
                using (var ux = Registry.LocalMachine.CreateSubKey(Ux))
                {
                    ux.SetValue("ActiveHoursStart", 7, RegistryValueKind.DWord);
                    ux.SetValue("ActiveHoursEnd", 1, RegistryValueKind.DWord);
                }
            }
            catch (Exception ex) { log.LogWarning("could not set Windows Update restart hours: {Msg}", ex.Message); }
        }
        if (_toldOn == DateTime.Today) return;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(Pending);
            if (k is null) return;
            _toldOn = DateTime.Today;
            events.Add("update_restart_pending", "Windows installed updates and needs a restart. Restart it from the PCs page when he isn't playing.");
        }
        catch { /* can't tell: say nothing */ }
    }
}
