using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;

namespace KidsPc.Helper;

/// <summary>What a program wants: its path, its options, and nothing else.</summary>
public sealed record AdminWish(string Exe, string Args);

/// <summary>
/// Reads which program Windows' administrator password box is about.
///
/// The box is consent.exe, started by Windows' Application Information service as "consent.exe [service's process id]
/// [size] [address]": the question itself sits in the service's memory. The layout is not documented by Microsoft; it was
/// read off Windows 11 24H2 / Server 2025 (build 26100) on 2026-12-22: at 0xD0, 0xD8 and 0xE0, the offsets of three texts: the
/// program, the program again, and its full command line. Anything that doesn't fit exactly (another kind of question, a
/// Windows version that changed it) gives null, and the box is left on the screen as before.
/// </summary>
public static class ConsentBox
{
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr read);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);

    private const uint VmRead = 0x10, QueryLimited = 0x1000;
    private const int ProgramAt = 0xD0, CommandLineAt = 0xE0, TextsFrom = 0xE8;

    /// <summary>The box on this session's screen now, if any.</summary>
    public static Process? On(uint session)
    {
        Process? found = null;
        foreach (var p in Process.GetProcessesByName("consent"))
        {
            if (found is null && p.SessionId == (int)session && IsWindowsOwn(p)) found = p;
            else p.Dispose();
        }
        return found;
    }

    /// <summary>Only Windows' own consent.exe: a program of the kid's with that name must not steer this service.</summary>
    private static bool IsWindowsOwn(Process p)
    {
        try { return string.Equals(p.MainModule?.FileName, Path.Combine(Environment.SystemDirectory, "consent.exe"), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    public static string CommandLine(int pid)
    {
        using var searcher = new ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {pid}");
        return searcher.Get().Cast<ManagementObject>().Select(m => m["CommandLine"] as string).FirstOrDefault() ?? "";
    }

    public static AdminWish? Read(int consentPid)
    {
        var line = CommandLine(consentPid);
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4 || !int.TryParse(parts[^3], out var pid) || !int.TryParse(parts[^2], out var size) || size is < TextsFrom or > 1 << 20
            || !long.TryParse(parts[^1], System.Globalization.NumberStyles.HexNumber, null, out var address)) return null;
        var h = OpenProcess(VmRead | QueryLimited, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var data = new byte[size];
            return ReadProcessMemory(h, (IntPtr)address, data, size, out var read) && read == size ? Parse(data) : null;
        }
        finally { CloseHandle(h); }
    }

    public static AdminWish? Parse(byte[] data)
    {
        if (data.Length < TextsFrom || BitConverter.ToInt64(data, 0) != data.Length) return null;
        if (Text(data, ProgramAt) is not { } exe || Text(data, CommandLineAt) is not { } line) return null;
        if (!Path.IsPathFullyQualified(exe) || exe.StartsWith(@"\\") || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(exe)) return null;
        return Split(exe, line);
    }

    /// <summary>Takes the program off its command line; what is left are its options. Null when the two don't belong together.</summary>
    public static AdminWish? Split(string exe, string line)
    {
        // The command line starts with the program, in quotes or not, by full path or by name. What follows are its options.
        line = line.Trim();
        string first, args;
        if (line.StartsWith('"'))
        {
            var end = line.IndexOf('"', 1);
            if (end < 0) return null;
            (first, args) = (line[1..end], line[(end + 1)..]);
        }
        else if (line.StartsWith(exe, StringComparison.OrdinalIgnoreCase)) (first, args) = (exe, line[exe.Length..]);
        else
        {
            var space = line.IndexOf(' ');
            (first, args) = space < 0 ? (line, "") : (line[..space], line[space..]);
        }
        var name = Path.GetFileName(first);
        return name.Equals(Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase) || name.Equals(Path.GetFileNameWithoutExtension(exe), StringComparison.OrdinalIgnoreCase)
            ? new(exe, args.Trim()) : null;
    }

    private static string? Text(byte[] data, int at)
    {
        var from = BitConverter.ToInt64(data, at);
        if (from < TextsFrom || from >= data.Length || from % 2 != 0) return null;
        for (var i = (int)from; i + 1 < data.Length; i += 2)
            if (data[i] == 0 && data[i + 1] == 0) return Encoding.Unicode.GetString(data, (int)from, i - (int)from);
        return null;
    }
}
