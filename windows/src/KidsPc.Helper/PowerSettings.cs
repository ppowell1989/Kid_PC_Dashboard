using System.Runtime.InteropServices;

namespace KidsPc.Helper;

/// <summary>
/// Keeps the kid PC reachable from the hub: Windows' default sleep timer put both real PCs to sleep within an hour of
/// the kids leaving them (2026-12-17), so nothing could reach them overnight (updates, driver installs, the hardware
/// test, a parent's "Check the PC"). On mains power the PC no longer sleeps or hibernates by itself; the screen still
/// turns off after 15 minutes. The kids' own Sleep button and a parent's Shut down still work. Applied at each start,
/// so a Windows update that resets the plan is undone.
/// </summary>
public sealed class PowerSettings(ILogger<PowerSettings> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), ct);
        foreach (var args in new[] { "/change standby-timeout-ac 0", "/change hibernate-timeout-ac 0", "/change monitor-timeout-ac 15" })
        {
            try
            {
                var (code, output) = PcHealth.Run("powercfg.exe", args, 15_000);
                if (code != 0) log.LogWarning("powercfg {Args}: {Code} {Output}", args, code, output.Trim());
            }
            catch (Exception ex) { log.LogWarning("powercfg {Args}: {Msg}", args, ex.Message); }
        }
        log.LogInformation("power: no sleep on mains power, screen off after 15 minutes");
    }

    // ------------------------------------------------------------------------------------------------ stay awake

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct REASON_CONTEXT
    {
        public uint Version, Flags;
        public string SimpleReasonString;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr PowerCreateRequest(ref REASON_CONTEXT context);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool PowerSetRequest(IntPtr request, int type);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool PowerClearRequest(IntPtr request, int type);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    /// <summary>Holds the PC awake (not the screen) until disposed, whatever its sleep timer says. Windows counts idle
    /// from the keyboard and mouse, not the CPU, so a busy PC still sleeps without this.</summary>
    public static IDisposable StayAwake(string why) => new Awake(why);

    private sealed class Awake : IDisposable
    {
        private const int PowerRequestSystemRequired = 1;
        private IntPtr _h;

        public Awake(string why)
        {
            var ctx = new REASON_CONTEXT { Version = 0, Flags = 1 /* POWER_REQUEST_CONTEXT_SIMPLE_STRING */, SimpleReasonString = why };
            _h = PowerCreateRequest(ref ctx);
            if (_h == IntPtr.Zero || _h == new IntPtr(-1) || !PowerSetRequest(_h, PowerRequestSystemRequired)) _h = IntPtr.Zero;
        }

        public void Dispose()
        {
            if (_h == IntPtr.Zero) return;
            PowerClearRequest(_h, PowerRequestSystemRequired);
            CloseHandle(_h);
            _h = IntPtr.Zero;
        }
    }
}
