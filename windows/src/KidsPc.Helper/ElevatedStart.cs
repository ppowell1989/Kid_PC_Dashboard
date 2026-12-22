using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace KidsPc.Helper;

/// <summary>
/// Starts one program with administrator rights as the kid himself, on his screen, after a parent approved it. His
/// account stays a standard one: Windows is asked for a one-off sign-in token of his that also carries the
/// Administrators group (only a service running as SYSTEM may ask), and only this program gets it. It has to be his own
/// account, not a parent's: Steam refuses a game that runs as another Windows user.
/// </summary>
public static class ElevatedStart
{
    [StructLayout(LayoutKind.Sequential)] private struct LSA_STRING { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct LUID { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)] private struct QUOTA_LIMITS { public UIntPtr A, B, C, D, E; public long F; }
    [StructLayout(LayoutKind.Sequential)] private struct TOKEN_SOURCE { [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public byte[] Name; public LUID Id; }
    [StructLayout(LayoutKind.Sequential)] private struct SID_AND_ATTRIBUTES { public IntPtr Sid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct S4U { public int MessageType; public uint Flags; public LSA_STRING User, Domain; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)] private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("secur32.dll")] private static extern int LsaConnectUntrusted(out IntPtr lsa);
    [DllImport("secur32.dll")] private static extern int LsaDeregisterLogonProcess(IntPtr lsa);
    [DllImport("secur32.dll")] private static extern int LsaLookupAuthenticationPackage(IntPtr lsa, ref LSA_STRING name, out uint package);
    [DllImport("secur32.dll")] private static extern int LsaFreeReturnBuffer(IntPtr buffer);
    [DllImport("secur32.dll")]
    private static extern int LsaLogonUser(IntPtr lsa, ref LSA_STRING origin, int logonType, uint package, IntPtr info, int infoLength, IntPtr localGroups,
        ref TOKEN_SOURCE source, out IntPtr profile, out int profileLength, out LUID logonId, out IntPtr token, out QUOTA_LIMITS quotas, out int subStatus);
    [DllImport("advapi32.dll")] private static extern int LsaNtStatusToWinError(int status);
    [DllImport("wtsapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool WTSQueryUserToken(uint session, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int kind, IntPtr info, int length, out int needed);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(IntPtr token, int kind, IntPtr info, int length);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr copy);
    [DllImport("userenv.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool inherit);
    [DllImport("userenv.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyEnvironmentBlock(IntPtr environment);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUser(IntPtr token, string? application, StringBuilder commandLine, IntPtr pa, IntPtr ta,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, IntPtr environment, string? directory, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);

    private const int TokenGroups = 2, TokenSessionId = 12, TokenElevationType = 18, TokenLinkedToken = 19, TokenIntegrityLevel = 25;
    private const int NetworkLogon = 3, S4ULogon = 12, LimitedToken = 3;
    private const uint Mandatory = 1, ByDefault = 2, EnabledGroup = 4, Owner = 8, LogonIdGroup = 0xC0000000, Integrity = 0x20;
    private const uint TokenAll = 0xF01FF, UnicodeEnvironment = 0x400;

    /// <summary>Starts <paramref name="exe"/> in a session as <paramref name="user"/> (a local account) with administrator rights. Returns its process id.</summary>
    public static int Start(uint session, string user, string exe, string args, string? directory)
    {
        if (!WTSQueryUserToken(session, out var his)) throw Failed("WTSQueryUserToken");
        IntPtr token = IntPtr.Zero, env = IntPtr.Zero;
        try
        {
            token = AdminToken(session, user, LogonSid(his));
            if (!CreateEnvironmentBlock(out env, token, false)) env = IntPtr.Zero;
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = @"winsta0\default" };
            var line = new StringBuilder(args == "" ? $"\"{exe}\"" : $"\"{exe}\" {args}");
            if (!CreateProcessAsUser(token, exe, line, IntPtr.Zero, IntPtr.Zero, false, env == IntPtr.Zero ? 0 : UnicodeEnvironment, env,
                    Directory.Exists(directory) ? directory : Path.GetDirectoryName(exe), ref si, out var pi)) throw Failed("CreateProcessAsUser");
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return pi.dwProcessId;
        }
        finally
        {
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            if (token != IntPtr.Zero) CloseHandle(token);
            CloseHandle(his);
        }
    }

    private static Win32Exception Failed(string what, int? code = null)
    {
        var e = new Win32Exception(code ?? Marshal.GetLastWin32Error());
        return new Win32Exception(e.NativeErrorCode, $"{what}: {e.Message} ({e.NativeErrorCode})");
    }

    /// <summary>The session's own logon id: without it the program couldn't open a window on his desktop.</summary>
    private static SecurityIdentifier LogonSid(IntPtr token)
    {
        GetTokenInformation(token, TokenGroups, IntPtr.Zero, 0, out var size);
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(token, TokenGroups, buf, size, out _)) throw Failed("TokenGroups");
            for (var i = 0; i < Marshal.ReadInt32(buf); i++)
            {
                var g = Marshal.PtrToStructure<SID_AND_ATTRIBUTES>(buf + IntPtr.Size + i * Marshal.SizeOf<SID_AND_ATTRIBUTES>());
                if ((g.Attributes & LogonIdGroup) == LogonIdGroup) return new SecurityIdentifier(g.Sid);
            }
            throw new InvalidOperationException("his sign-in has no logon id");
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static IntPtr AdminToken(uint session, string user, SecurityIdentifier logon)
    {
        var free = new List<IntPtr>();
        IntPtr Alloc(int n) { var p = Marshal.AllocHGlobal(n); free.Add(p); return p; }
        LSA_STRING Ansi(string s) { var p = Marshal.StringToHGlobalAnsi(s); free.Add(p); return new() { Length = (ushort)s.Length, MaximumLength = (ushort)(s.Length + 1), Buffer = p }; }
        IntPtr Sid(SecurityIdentifier s) { var b = new byte[s.BinaryLength]; s.GetBinaryForm(b, 0); var p = Alloc(b.Length); Marshal.Copy(b, 0, p, b.Length); return p; }

        IntPtr lsa = IntPtr.Zero, first = IntPtr.Zero, linked = IntPtr.Zero;
        try
        {
            var st = LsaConnectUntrusted(out lsa);
            if (st != 0) throw Failed("LsaConnectUntrusted", LsaNtStatusToWinError(st));
            var name = Ansi("MICROSOFT_AUTHENTICATION_PACKAGE_V1_0");
            st = LsaLookupAuthenticationPackage(lsa, ref name, out var package);
            if (st != 0) throw Failed("LsaLookupAuthenticationPackage", LsaNtStatusToWinError(st));

            // MSV1_0_S4U_LOGON, with its two strings right behind it in the same block.
            byte[] u = Encoding.Unicode.GetBytes(user), d = Encoding.Unicode.GetBytes(Environment.MachineName);
            var head = Marshal.SizeOf<S4U>();
            var info = Alloc(head + u.Length + d.Length);
            Marshal.Copy(u, 0, info + head, u.Length);
            Marshal.Copy(d, 0, info + head + u.Length, d.Length);
            Marshal.StructureToPtr(new S4U
            {
                MessageType = S4ULogon,
                User = new() { Length = (ushort)u.Length, MaximumLength = (ushort)u.Length, Buffer = info + head },
                Domain = new() { Length = (ushort)d.Length, MaximumLength = (ushort)d.Length, Buffer = info + head + u.Length },
            }, info, false);

            (SecurityIdentifier Sid, uint Attributes)[] extra =
            [
                (new(WellKnownSidType.BuiltinAdministratorsSid, null), Mandatory | ByDefault | EnabledGroup | Owner),
                (new(WellKnownSidType.InteractiveSid, null), Mandatory | ByDefault | EnabledGroup),
                (logon, Mandatory | ByDefault | EnabledGroup | LogonIdGroup),
            ];
            var one = Marshal.SizeOf<SID_AND_ATTRIBUTES>();
            var groups = Alloc(IntPtr.Size + extra.Length * one);
            Marshal.WriteInt32(groups, extra.Length);
            for (var i = 0; i < extra.Length; i++)
                Marshal.StructureToPtr(new SID_AND_ATTRIBUTES { Sid = Sid(extra[i].Sid), Attributes = extra[i].Attributes }, groups + IntPtr.Size + i * one, false);

            var origin = Ansi("KidsPc");
            var source = new TOKEN_SOURCE { Name = Encoding.ASCII.GetBytes("KidsPc\0\0") };
            st = LsaLogonUser(lsa, ref origin, NetworkLogon, package, info, head + u.Length + d.Length, groups, ref source,
                out var profile, out _, out _, out first, out _, out var sub);
            if (st != 0) throw Failed($"LsaLogonUser 0x{st:X8}/0x{sub:X8}", LsaNtStatusToWinError(st));
            if (profile != IntPtr.Zero) LsaFreeReturnBuffer(profile);

            // With UAC on, Windows may hand back the trimmed half of an administrator's token: take the full half.
            var full = first;
            if (ReadInt(first, TokenElevationType) == LimitedToken)
            {
                var p = Alloc(IntPtr.Size);
                if (!GetTokenInformation(first, TokenLinkedToken, p, IntPtr.Size, out _)) throw Failed("TokenLinkedToken");
                full = linked = Marshal.ReadIntPtr(p);
            }
            if (!DuplicateTokenEx(full, TokenAll, IntPtr.Zero, 2, 1, out var primary)) throw Failed("DuplicateTokenEx");
            try
            {
                var s = Alloc(4);
                Marshal.WriteInt32(s, (int)session);
                if (!SetTokenInformation(primary, TokenSessionId, s, 4)) throw Failed("TokenSessionId");
                var il = Alloc(one);
                Marshal.StructureToPtr(new SID_AND_ATTRIBUTES { Sid = Sid(new SecurityIdentifier("S-1-16-12288")), Attributes = Integrity }, il, false);
                if (!SetTokenInformation(primary, TokenIntegrityLevel, il, one)) throw Failed("TokenIntegrityLevel");
                return primary;
            }
            catch { CloseHandle(primary); throw; }
        }
        finally
        {
            if (linked != IntPtr.Zero) CloseHandle(linked);
            if (first != IntPtr.Zero) CloseHandle(first);
            if (lsa != IntPtr.Zero) LsaDeregisterLogonProcess(lsa);
            foreach (var p in free) Marshal.FreeHGlobal(p);
        }
    }

    private static int ReadInt(IntPtr token, int kind)
    {
        var p = Marshal.AllocHGlobal(4);
        try { return GetTokenInformation(token, kind, p, 4, out _) ? Marshal.ReadInt32(p) : 0; }
        finally { Marshal.FreeHGlobal(p); }
    }
}
