using System.IO;

namespace KidsPc.Shell;

/// <summary>What the kid screen did by itself (hid or brought back a store window, restarted a stuck launcher, crashed),
/// one line each, in the kid's own %LOCALAPPDATA%\KidsPc\shell.log. The helper puts the end of it in "Check the PC".
/// Without it a kid screen that crashed and came back left no trace of why.</summary>
internal static class ShellLog
{
    private const long MaxBytes = 200_000;
    private static readonly object Gate = new();
    private static readonly string File = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KidsPc", "shell.log");

    public static void Write(string line)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(File)!);
                if (new FileInfo(File) is { Exists: true, Length: > MaxBytes }) System.IO.File.Move(File, File + ".old", overwrite: true);
                System.IO.File.AppendAllText(File, $"{DateTime.Now:MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
        }
        catch { /* a log line is never worth a crash */ }
    }
}
