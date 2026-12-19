using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using KidsPc.Shared;
using Microsoft.Win32.SafeHandles;

namespace KidsPc.Helper;

/// <summary>
/// Keeps the kid screen up while the kid is signed in, on its own quick loop (every 2 seconds) so a slow or
/// unreachable hub never delays it:
///  - if the kid screen is gone (closed, ended, crashed for good), a new one is started in his session within a few
///    seconds; if it won't stay up (twice in two minutes) he is signed out, because a session without it is a
///    session nothing is watching;
///  - every kid screen that starts is made impossible to end or tamper with from his own account (Task Manager,
///    taskkill or any program of his): only Windows, this service and administrators can stop it.
/// It stands aside only while an update is actually signing him out to install.
/// </summary>
public sealed class ShellWatchdog(DeviceConfig cfg, EventQueue events, Updater updater, ILogger<ShellWatchdog> log) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(2);

    /// <summary>Looks in a row without the kid screen before a new one is started: long enough for a sign-in that is
    /// still on its way and for the screen's own restart after a crash (it starts a fresh copy of itself at once).</summary>
    private const int MissingLooksNeeded = 3;

    private int _missing;
    private DateTimeOffset _lastStart;
    private DateTimeOffset _signedInAt = DateTimeOffset.MaxValue;
    private readonly HashSet<int> _guarded = [];
    private string? _kidSid;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { Look(); }
            catch (Exception ex) { log.LogWarning("could not check the kid screen: {Msg}", ex.Message); }
            await Task.Delay(Every, ct);
        }
    }

    private void Look()
    {
        var kidHere = Sessions.KidIsAtConsole(cfg.KidUser);
        if (!kidHere || !File.Exists(KidLockdown.ShellExe))
        {
            _missing = 0;
            _signedInAt = DateTimeOffset.MaxValue;
            return;
        }
        if (_signedInAt == DateTimeOffset.MaxValue) _signedInAt = DateTimeOffset.Now;
        var session = Sessions.ConsoleSessionId;
        var running = false;
        foreach (var p in Process.GetProcessesByName("KidsPcShell"))
        {
            using (p)
            {
                if ((uint)p.SessionId != session) continue;
                running = true;
                if (!_guarded.Contains(p.Id)) Guard(p);
            }
        }
        if (_guarded.Count > 50) _guarded.Clear();
        // DesktopMode: the ordinary Windows desktop on purpose (a parent signing in to the Store), so no kid screen to start.
        if (running || updater.SigningOut || DesktopMode.On) { _missing = 0; return; }
        // Windows starts the kid screen itself at sign-in; give it time before stepping in.
        if (DateTimeOffset.Now - _signedInAt < TimeSpan.FromSeconds(20)) return;
        if (++_missing < MissingLooksNeeded) return;
        _missing = 0;
        var again = DateTimeOffset.Now - _lastStart < TimeSpan.FromMinutes(2);
        _lastStart = DateTimeOffset.Now;
        if (!again)
        {
            try
            {
                Sessions.StartAs(session, KidLockdown.ShellExe);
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

    // ------------------------------------------------------------------ guarding the kid screen's process

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKernelObjectSecurity(SafeProcessHandle handle, uint what, byte[] descriptor);

    private const uint READ_CONTROL = 0x20000, WRITE_DAC = 0x40000, WRITE_OWNER = 0x80000;
    private const uint OWNER_SECURITY_INFORMATION = 1, DACL_SECURITY_INFORMATION = 4;

    // What his account may still do to the kid screen's process: look at it (Windows' own tools for reading the
    // screen, input methods and the like do) and wait for it. Not end it, pause it, change it or its rights.
    // QUERY_INFORMATION | VM_READ | QUERY_LIMITED_INFORMATION | SYNCHRONIZE | READ_CONTROL
    private const int KidMay = 0x400 | 0x10 | 0x1000 | 0x100000 | 0x20000;

    /// <summary>Owner SYSTEM; full control for SYSTEM and Administrators; look-only for him and for whoever owns it.
    /// The process keeps every right over itself (a program's handle to itself is not checked).</summary>
    private void Guard(Process p)
    {
        try
        {
            _kidSid ??= ((SecurityIdentifier)new NTAccount(cfg.KidUser).Translate(typeof(SecurityIdentifier))).Value;
            var sddl = $"O:SYD:(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x{KidMay:x};;;{_kidSid})(A;;0x{KidMay:x};;;OW)";
            var sd = new RawSecurityDescriptor(sddl);
            var bytes = new byte[sd.BinaryLength];
            sd.GetBinaryForm(bytes, 0);
            using var h = OpenProcess(READ_CONTROL | WRITE_DAC | WRITE_OWNER, false, p.Id);
            if (h.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if (!SetKernelObjectSecurity(h, OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION, bytes)
                && !SetKernelObjectSecurity(h, DACL_SECURITY_INFORMATION, bytes))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            _guarded.Add(p.Id);
            log.LogInformation("kid screen {Pid} can't be ended from the kid's account", p.Id);
        }
        catch (Exception ex)
        {
            _guarded.Add(p.Id);     // once per process is enough to know it failed
            log.LogWarning("could not guard the kid screen {Pid}: {Msg}", p.Id, ex.Message);
        }
    }
}
