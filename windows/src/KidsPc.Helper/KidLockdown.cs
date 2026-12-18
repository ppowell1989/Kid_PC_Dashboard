using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using KidsPc.Shared;
using Microsoft.Win32;

namespace KidsPc.Helper;

/// <summary>
/// Keeps the kid's account the way setup left it, every few seconds while he is signed in:
///  - the Windows settings that keep system panels off his screen, put back if they ever change (this is also how
///    a PC set up by an older build gets settings a newer build adds);
///  - his sign-in still starts the kid screen and not something else, both as his own Winlogon shell and as the
///    "custom user interface" policy, which Windows reads first;
///  - the policy keys holding all of that are read-only for his account, so nothing he runs can change them.
/// Keeping the kid screen itself running is <see cref="ShellWatchdog"/>'s job. A parent's own sign-in is never touched.
/// </summary>
public sealed class KidLockdown(DeviceConfig cfg, EventQueue events, ILogger<KidLockdown> log)
{
    public static readonly string ShellExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Shell", "KidsPcShell.exe"));

    /// <summary>Keys his account may read but not change. Windows makes its own policy keys like this; these are made
    /// by setup (as an administrator, in his registry), so they would otherwise inherit his full control.</summary>
    private static readonly string[] ReadOnlyKeys =
    [
        @"Software\Microsoft\Windows\CurrentVersion\Policies",
        @"Software\Microsoft\Windows\CurrentVersion\Policies\System",
        @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer",
        @"Software\Policies\Microsoft\Windows\System",
        @"Software\Policies\Microsoft\Windows\Explorer",
    ];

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
    private bool _checkedOnce;

    public void Tick(bool kidHere)
    {
        if (!kidHere || !File.Exists(ShellExe)) return;
        try { KeepSettings(); }
        catch (Exception ex) { log.LogWarning("could not check the kid's Windows settings: {Msg}", ex.Message); }
    }

    private void KeepSettings()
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
        foreach (var key in new[] { @"Software\Microsoft\Windows NT\CurrentVersion\Winlogon", @"Software\Microsoft\Windows\CurrentVersion\Policies\System" })
        {
            using var k = hive.CreateSubKey(key, writable: true);
            if (string.Equals(k.GetValue("Shell") as string, ShellExe, StringComparison.OrdinalIgnoreCase)) continue;
            k.SetValue("Shell", ShellExe, RegistryValueKind.String);
            changed.Add(key.Contains("Policies") ? "Shell policy" : "Shell");
        }
        foreach (var key in ReadOnlyKeys)
        {
            try { if (MakeReadOnly(hive, key)) log.LogInformation("made {Key} read-only for the kid", key); }
            catch (Exception ex) { log.LogWarning("could not protect {Key}: {Msg}", key, ex.Message); }
        }
        if (changed.Count == 0) return;
        log.LogInformation("put back the kid's Windows settings: {Names}", string.Join(", ", changed));
        // The first pass after an update adds whatever is new in this build; that is not worth a line on the
        // dashboard. Anything that changes after that was changed on the PC.
        if (!first) events.Add("lockdown_restored", string.Join(", ", changed));
    }

    /// <summary>SYSTEM and Administrators full control, his account read only, nothing inherited from above.
    /// True when it had to change.</summary>
    private bool MakeReadOnly(RegistryKey hive, string key)
    {
        using var k = hive.CreateSubKey(key, writable: true);
        var kid = new SecurityIdentifier(_sid!);
        var current = k.GetAccessControl();
        var kidWrites = current.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<RegistryAccessRule>()
            .Any(r => r.AccessControlType == AccessControlType.Allow
                      && (r.IdentityReference.Equals(kid) || r.IdentityReference.Value is "S-1-5-11" or "S-1-5-32-545" or "S-1-1-0" or "S-1-3-4" or "S-1-3-0")
                      && (r.RegistryRights & (RegistryRights.SetValue | RegistryRights.CreateSubKey | RegistryRights.Delete | RegistryRights.ChangePermissions | RegistryRights.TakeOwnership)) != 0);
        if (!kidWrites && current.AreAccessRulesProtected) return false;
        var sec = new RegistrySecurity();
        sec.SetAccessRuleProtection(true, false);
        var all = InheritanceFlags.ContainerInherit;
        sec.AddAccessRule(new RegistryAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), RegistryRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new RegistryAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), RegistryRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new RegistryAccessRule(kid, RegistryRights.ReadKey, all, PropagationFlags.None, AccessControlType.Allow));
        // The owner of a key may always change who can write it, so the owner is Administrators, not him. If Windows
        // won't hand ownership over, the read-only rights still go on.
        try
        {
            var withOwner = new RegistrySecurity();
            withOwner.SetSecurityDescriptorBinaryForm(sec.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
            withOwner.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            k.SetAccessControl(withOwner);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or PrivilegeNotHeldException)
        {
            k.SetAccessControl(sec);
        }
        return true;
    }

    // ---- start a program as the signed-in user, from this service

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUser(IntPtr token, string? application, System.Text.StringBuilder commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags,
        IntPtr environment, string? currentDirectory, ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;

    public static void StartInSession(uint session, string exe) => StartAs(session, exe, "");

    /// <summary>Starts a program as whoever is signed in to that session (the kid), on his screen. Returns its process id.</summary>
    internal static int StartAs(uint session, string exe, string args)
    {
        if (!WTSQueryUserToken(session, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var env = IntPtr.Zero;
        try
        {
            if (!CreateEnvironmentBlock(out env, token, false)) env = IntPtr.Zero;
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = @"winsta0\default" };
            var cmd = new System.Text.StringBuilder(args == "" ? $"\"{exe}\"" : $"\"{exe}\" {args}");
            if (!CreateProcessAsUser(token, exe, cmd, IntPtr.Zero, IntPtr.Zero, false,
                    env == IntPtr.Zero ? 0 : CREATE_UNICODE_ENVIRONMENT, env, Path.GetDirectoryName(exe), ref si, out var pi))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return pi.dwProcessId;
        }
        finally
        {
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            CloseHandle(token);
        }
    }
}
