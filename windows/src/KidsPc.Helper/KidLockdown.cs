using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using KidsPc.Shared;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// Keeps the kid's account the way setup left it, every few seconds while he is signed in:
///  - the Windows settings that keep system panels off his screen (they live in his own part of the
///    registry, which his account may write, so they are put back if they ever change; this is also how
///    a PC set up by an older build gets settings a newer build adds);
///  - his sign-in still starts the kid screen and not something else;
///  - the kid screen is running. If it was closed, it is started again; if that fails he is signed out,
///    because a session without it is a session nothing is watching.
/// A parent's own sign-in is never touched.
/// </summary>
public sealed class KidLockdown(DeviceConfig cfg, EventQueue events, DefaultApps defaults, ILogger<KidLockdown> log)
{
    private static readonly string ShellExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Shell", "KidsPcShell.exe"));

    /// <summary>Ticks in a row without the kid screen before it is started again. Long enough for a sign-in
    /// that is still on its way, and for the screen's own restart after a crash.</summary>
    private const int MissingTicksNeeded = 3;

    private static readonly (string Key, string Name, int Value)[] Policies =
    [
        (@"Software\Microsoft\Windows\CurrentVersion\Policies\System", "DisableTaskMgr", 1),
        (@"Software\Microsoft\Windows\CurrentVersion\Policies\System", "DisableRegistryTools", 1),
        (@"Software\Microsoft\Windows\CurrentVersion\Policies\System", "DisableChangePassword", 1),
        (@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoRun", 1),
        (@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoControlPanel", 1),
        (@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoWinKeys", 1),               // Win+ shortcuts
        (@"Software\Policies\Microsoft\Windows\System", "DisableCMD", 1),
        (@"Software\Policies\Microsoft\Windows\Explorer", "DisableControlCenter", 1),                    // Quick Settings (Win+A)
        (@"Software\Policies\Microsoft\Windows\Explorer", "DisableNotificationCenter", 1),               // notifications and calendar (Win+N)
    ];

    private string? _sid;
    private bool? _desktopWas;      // desktop mode as last seen: a change signs him out so his next sign-in gets the other one
    private int _missing;
    private DateTimeOffset _lastStart;
    private bool _checkedOnce;

    public void Tick(bool kidHere, uint session, bool updating)
    {
        if (!kidHere || !File.Exists(ShellExe)) { _missing = 0; return; }
        var desktop = DesktopMode.On;
        if (!desktop && DesktopMode.Until is not null) DesktopMode.Stop();   // its time is up
        try { KeepSettings(desktop); }
        catch (Exception ex) { log.LogWarning("could not check the kid's Windows settings: {Msg}", ex.Message); }
        if (_desktopWas is { } was && was != desktop)
        {
            // The sign-in he has now started the other one: sign him out, so the next sign-in gets the right one.
            log.LogInformation(desktop ? "desktop mode on: signing the kid out so his next sign-in gets the Windows desktop"
                                       : "desktop mode over: signing the kid out so his next sign-in gets the kid screen");
            events.Add("desktop_mode", desktop ? "on" : "off");
            _desktopWas = desktop;
            Sessions.SignOut(session);
            return;
        }
        _desktopWas = desktop;
        if (desktop) { _missing = 0; return; }   // the Windows desktop on purpose: nothing to restart
        try { KeepShell(session, updating); }
        catch (Exception ex) { log.LogWarning("could not check the kid screen: {Msg}", ex.Message); }
    }

    private void KeepSettings(bool desktop)
    {
        _sid ??= ((SecurityIdentifier)new NTAccount(cfg.KidUser).Translate(typeof(SecurityIdentifier))).Value;
        using var hive = Registry.Users.OpenSubKey(_sid, writable: true);
        if (hive is null) return;       // his registry is only there while he is signed in
        var first = !_checkedOnce;
        _checkedOnce = true;
        var changed = new List<string>();
        foreach (var (key, name, value) in Policies)
        {
            using var k = hive.CreateSubKey(key, writable: true);
            if (k.GetValue(name) is int now && now == value) continue;
            k.SetValue(name, value, RegistryValueKind.DWord);
            changed.Add(name);
        }
        using (var winlogon = hive.CreateSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Winlogon", writable: true))
        {
            var shell = desktop ? "explorer.exe" : ShellExe;
            if (!string.Equals(winlogon.GetValue("Shell") as string, shell, StringComparison.OrdinalIgnoreCase))
            {
                winlogon.SetValue("Shell", shell, RegistryValueKind.String);
                changed.Add("Shell");
            }
        }
        // Links, web pages and PDFs open in Chrome (see DefaultApps).
        try { changed.AddRange(defaults.KeepKidClasses(hive).Select(n => $"opens {n} in Chrome")); }
        catch (Exception ex) { log.LogWarning("could not set Chrome for the kid's links: {Msg}", ex.Message); }
        if (changed.Count == 0) return;
        log.LogInformation("put back the kid's Windows settings: {Names}", string.Join(", ", changed));
        // The first pass after an update adds whatever is new in this build; that is not worth a line on the
        // dashboard. Anything that changes after that was changed on the PC.
        if (!first) events.Add("lockdown_restored", string.Join(", ", changed));
    }

    private void KeepShell(uint session, bool updating)
    {
        var running = false;
        foreach (var p in Process.GetProcessesByName("KidsPcShell"))
        {
            using (p) { if ((uint)p.SessionId == session) running = true; }
        }
        if (running || updating) { _missing = 0; return; }
        if (++_missing < MissingTicksNeeded) return;
        _missing = 0;
        // Twice in two minutes means it will not stay up (or he found a way to keep closing it).
        var again = DateTimeOffset.Now - _lastStart < TimeSpan.FromMinutes(2);
        _lastStart = DateTimeOffset.Now;
        if (!again)
        {
            try
            {
                Sessions.StartAs(session, ShellExe);
                log.LogWarning("the kid screen was not running; started it again");
                events.Add("shell_restarted", "");
                return;
            }
            catch (Exception ex) { log.LogWarning("could not start the kid screen: {Msg}", ex.Message); }
        }
        log.LogWarning("the kid screen will not stay up; signing the kid out");
        events.Add("shell_restarted", "signed out");
        Sessions.SignOut(session);
    }
}
