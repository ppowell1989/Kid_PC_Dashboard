using System.ComponentModel;
using System.Runtime.InteropServices;

namespace KidsPc.Helper;

/// <summary>Who is signed in at the console. Enforcement only applies to the kid's own session,
/// so a parent signing in with their admin account is left alone.</summary>
public static class Sessions
{
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSLogoffSession(IntPtr server, uint sessionId, [MarshalAs(UnmanagedType.Bool)] bool wait);

    private const int WTSUserName = 5;

    public static uint ConsoleSessionId => WTSGetActiveConsoleSessionId();

    public static string? ConsoleUser()
    {
        var id = WTSGetActiveConsoleSessionId();
        if (id == 0xFFFFFFFF) return null;
        if (!WTSQuerySessionInformation(IntPtr.Zero, id, WTSUserName, out var buf, out _)) return null;
        try { return Marshal.PtrToStringUni(buf); }
        finally { WTSFreeMemory(buf); }
    }

    public static bool KidIsAtConsole(string kidUser) =>
        string.Equals(ConsoleUser(), kidUser, StringComparison.OrdinalIgnoreCase);

    /// <summary>Signs a session out, as if its user had picked Sign out. Returns at once; the session ends a few seconds later.</summary>
    public static bool SignOut(uint sessionId) => WTSLogoffSession(IntPtr.Zero, sessionId, false);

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

    /// <summary>Starts a program as whoever is signed in to <paramref name="session"/>, on their screen, from this service. Returns its process id.
    /// <paramref name="args"/> is the rest of the command line, already quoted.</summary>
    public static int StartAs(uint session, string exe, string? args = null)
    {
        if (!WTSQueryUserToken(session, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var env = IntPtr.Zero;
        try
        {
            if (!CreateEnvironmentBlock(out env, token, false)) env = IntPtr.Zero;
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = @"winsta0\default" };
            var cmd = new System.Text.StringBuilder(string.IsNullOrEmpty(args) ? $"\"{exe}\"" : $"\"{exe}\" {args}");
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

    // ---- the same, but waiting for it and keeping what it prints (Troubleshooter)

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string? application, System.Text.StringBuilder commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags,
        IntPtr environment, string? currentDirectory, ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint code);

    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const int STARTF_USESTDHANDLES = 0x100;

    /// <summary>A program started by <see cref="Launch"/>. Holding it keeps its process id from being given to another program.</summary>
    public sealed class Launched(IntPtr process, int pid) : IDisposable
    {
        public int Pid => pid;
        /// <summary>Null while it runs.</summary>
        public int? ExitCode => WaitForSingleObject(process, 0) == 0 && GetExitCodeProcess(process, out var code) ? unchecked((int)code) : null;
        public void Dispose() => CloseHandle(process);
    }

    /// <summary>Starts a program without a window, as this service (session null) or as whoever is signed in to a session,
    /// reading from and printing to the given files, which must have been opened inheritable.</summary>
    public static Launched Launch(uint? session, string exe, string args, Microsoft.Win32.SafeHandles.SafeFileHandle input, Microsoft.Win32.SafeHandles.SafeFileHandle output)
    {
        IntPtr token = IntPtr.Zero, env = IntPtr.Zero;
        if (session is { } id && !WTSQueryUserToken(id, out token)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(), dwFlags = STARTF_USESTDHANDLES,
                hStdInput = input.DangerousGetHandle(), hStdOutput = output.DangerousGetHandle(), hStdError = output.DangerousGetHandle(),
            };
            var cmd = new System.Text.StringBuilder($"\"{exe}\" {args}");
            var dir = Environment.SystemDirectory;
            PROCESS_INFORMATION pi;
            bool ok;
            if (session is null)
                ok = CreateProcess(exe, cmd, IntPtr.Zero, IntPtr.Zero, true, CREATE_NO_WINDOW, IntPtr.Zero, dir, ref si, out pi);
            else
            {
                si.lpDesktop = @"winsta0\default";
                if (!CreateEnvironmentBlock(out env, token, false)) env = IntPtr.Zero;
                ok = CreateProcessAsUser(token, exe, cmd, IntPtr.Zero, IntPtr.Zero, true,
                    CREATE_NO_WINDOW | (env == IntPtr.Zero ? 0 : CREATE_UNICODE_ENVIRONMENT), env, dir, ref si, out pi);
            }
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
            CloseHandle(pi.hThread);
            return new Launched(pi.hProcess, pi.dwProcessId);
        }
        finally
        {
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }
}
