using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace KidsPc.Helper;

/// <summary>
/// Makes a running Chrome read its rules again now. Chrome does that by itself only every 15 minutes, or when Windows
/// says group policy changed, and Windows says so only when it applied a policy file that really is new: asking for a
/// refresh (gpupdate, RefreshPolicyEx) does nothing on a home PC, which has no such file. So this keeps one harmless
/// number in the PC's own policy file and raises it. Measured 2026-12-23 on fresh Windows: 30 of 30 changes were in
/// Chrome about a second later, against none with a refresh alone.
/// Anything else in the PC's policy file stays as it is.
/// </summary>
public static class PolicyAnnouncer
{
    // The Windows part that applies registry policy, and the tool id that goes with it.
    private const string RegistryPart = "{35378EAC-683F-11D2-A89A-00C04FBBCFA2}", RegistryTool = "{D02B1F72-3407-48AE-BA88-E8213C6761F1}";
    private const string Section = "[General]";
    private static readonly byte[] Head = [0x50, 0x52, 0x65, 0x67, 1, 0, 0, 0];   // "PReg", version 1

    public static void Announce()
    {
        var dir = Path.Combine(Environment.SystemDirectory, "GroupPolicy");
        Directory.CreateDirectory(Path.Combine(dir, "Machine"));
        var pol = Path.Combine(dir, "Machine", "Registry.pol");
        var ini = Path.Combine(dir, "gpt.ini");
        var (text, version) = NextIni(File.Exists(ini) ? File.ReadAllText(ini) : "");
        File.WriteAllBytes(pol, WithNumber(File.Exists(pol) ? File.ReadAllBytes(pol) : [], version));
        File.WriteAllText(ini, text, Encoding.ASCII);
        if (!RefreshPolicyEx(true, 0)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    /// <summary>The policy file with our number set, and every other setting in it untouched.</summary>
    public static byte[] WithNumber(byte[] pol, uint number)
    {
        if (pol.Length == 0) pol = Head;
        if (!pol.AsSpan().StartsWith(Head)) throw new InvalidDataException("the PC's policy file isn't one we can read");
        var start = Encoding.Unicode.GetBytes("[SOFTWARE\\Policies\\KidsPc\0;ChromeRules\0;");
        byte[] semi = [(byte)';', 0], end = [(byte)']', 0], dword = [4, 0, 0, 0];   // type REG_DWORD, and also its size
        byte[] entry = [.. start, .. dword, .. semi, .. dword, .. semi, .. BitConverter.GetBytes(number), .. end];
        var at = pol.AsSpan().IndexOf(start);
        return at < 0 ? [.. pol, .. entry] : [.. pol[..at], .. entry, .. pol[Math.Min(pol.Length, at + entry.Length)..]];
    }

    /// <summary>gpt.ini with its version one higher (Windows applies the file only then) and registry policy listed.</summary>
    public static (string Text, uint Version) NextIni(string ini)
    {
        var lines = ini.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
        if (!lines.Any(l => l.Trim().Equals(Section, StringComparison.OrdinalIgnoreCase))) lines.Insert(0, Section);
        string Take(string key)
        {
            var i = lines.FindIndex(l => Regex.IsMatch(l, $@"^\s*{key}\s*=", RegexOptions.IgnoreCase));
            if (i < 0) return "";
            var value = lines[i][(lines[i].IndexOf('=') + 1)..].Trim();
            lines.RemoveAt(i);
            return value;
        }
        _ = uint.TryParse(Take("Version"), out var v);
        var machine = (v & 0xFFFF) % 0xFFFF + 1;             // the low half counts changes for the PC, the high half for users
        v = (v & 0xFFFF0000) | machine;
        var parts = Take("gPCMachineExtensionNames");
        if (!parts.Contains(RegistryPart, StringComparison.OrdinalIgnoreCase)) parts = $"[{RegistryPart}{RegistryTool}]{parts}";
        var at = lines.FindIndex(l => l.Trim().Equals(Section, StringComparison.OrdinalIgnoreCase));
        lines.InsertRange(at + 1, [$"gPCMachineExtensionNames={parts}", $"Version={v}"]);
        return (string.Join("\r\n", lines) + "\r\n", v);
    }

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RefreshPolicyEx([MarshalAs(UnmanagedType.Bool)] bool machine, uint options);
}
