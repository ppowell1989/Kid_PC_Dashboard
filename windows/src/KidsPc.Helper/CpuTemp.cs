using LibreHardwareMonitor.Hardware;

namespace KidsPc.Helper;

/// <summary>
/// The CPU's own temperature (Ryzen "Tctl/Tdie"). Windows has no way to read it, so this uses LibreHardwareMonitor's
/// library with the PawnIO driver: a small signed, open-source driver made for reading sensors safely (it replaced the
/// old WinRing0 driver that Windows Defender now blocks). The helper puts PawnIO on once, from winget or its GitHub
/// release, when a hardware test first needs it. Without it, <see cref="Now"/> is null and the test says so.
/// </summary>
public static class CpuTemp
{
    private static readonly object Gate = new();
    private static Computer? _pc;
    private static IHardware? _cpu;
    private static DateTime _openedAt;

    /// <summary>What happened with the sensor: "ok", "PawnIO not installed", or the error.</summary>
    public static string Status { get; private set; } = "not read yet";

    public static bool DriverInstalled
    {
        get { try { return DriverInstalledFresh(); } catch { return false; } }
    }

    /// <summary>Degrees C, or null. Cheap after the first call (about a millisecond): safe to call every few seconds.</summary>
    public static double? Now()
    {
        lock (Gate)
        {
            try
            {
                if (_cpu is null)
                {
                    if (!DriverInstalled) { Status = "PawnIO not installed"; return null; }
                    if (DateTime.UtcNow - _openedAt < TimeSpan.FromMinutes(5) && _pc is not null) return null;   // tried recently
                    Close();
                    _openedAt = DateTime.UtcNow;
                    _pc = new Computer { IsCpuEnabled = true };
                    _pc.Open();
                    _cpu = _pc.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
                    if (_cpu is null) { Status = "no CPU sensor found"; return null; }
                }
                _cpu.Update();
                var temps = _cpu.Sensors.Where(s => s.SensorType == SensorType.Temperature && s.Value is > 0 and < 125).ToList();
                var best = temps.FirstOrDefault(s => s.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase))
                           ?? temps.FirstOrDefault(s => s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                           ?? temps.FirstOrDefault(s => s.Name.Contains("Tdie", StringComparison.OrdinalIgnoreCase))
                           ?? temps.OrderByDescending(s => s.Value).FirstOrDefault();
                Status = best is null ? "CPU has no readable temperature" : "ok";
                return best?.Value is float v ? Math.Round(v, 1) : null;
            }
            catch (Exception ex)
            {
                Status = $"{ex.GetType().Name}: {ex.Message}";
                Close();
                return null;
            }
        }
    }

    private static void Close()
    {
        try { _pc?.Close(); } catch { }
        _pc = null;
        _cpu = null;
    }

    /// <summary>Puts the PawnIO driver on if it isn't: winget first, then the installer from its GitHub release.
    /// Returns what happened, in plain words.</summary>
    public static async Task<string> EnsureDriverAsync(HttpClient web, CancellationToken ct)
    {
        if (DriverInstalledFresh()) return "PawnIO already installed";
        var winget = KidsPc.Shared.Minecraft.WingetExe();
        if (winget != "")
        {
            var (code, output) = PcHealth.Run(winget, "install --id namazso.PawnIO -e --silent --accept-package-agreements --accept-source-agreements --disable-interactivity", 300_000);
            if (DriverInstalledFresh()) return "PawnIO installed from winget";
            Status = $"winget said {code}: {Tail(output)}";
        }
        var setup = Path.Combine(Path.GetTempPath(), "PawnIO_setup.exe");
        using (var r = await web.GetAsync("https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe", ct))
        {
            r.EnsureSuccessStatusCode();
            await using var f = File.Create(setup);
            await r.Content.CopyToAsync(f, ct);
        }
        var sig = PcHealth.Run("powershell.exe", $"-NoProfile -Command \"(Get-AuthenticodeSignature '{setup}').Status\"", 30_000).Output.Trim();
        if (!sig.Contains("Valid", StringComparison.OrdinalIgnoreCase)) return $"PawnIO installer signature is '{sig}', not installed";
        var (c2, o2) = PcHealth.Run(setup, "-install -silent", 180_000);
        try { File.Delete(setup); } catch { }
        return DriverInstalledFresh() ? "PawnIO installed from its GitHub release" : $"PawnIO install failed ({c2}): {Tail(o2)}";
    }

    // LibreHardwareMonitor's own PawnIo.IsInstalled is read once per process; look at the uninstall entry each time instead.
    private static bool DriverInstalledFresh()
    {
        foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
        {
            using var hk = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view);
            using var k = hk.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            if (k?.GetValue("DisplayVersion") is string) return true;
        }
        return false;
    }

    private static string Tail(string s) => s.Length > 300 ? s[^300..] : s.Trim();
}
