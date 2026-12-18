using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Management;
using System.Text.Json;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// What the PC's hardware is doing: graphics card temperature, fan and power (from NVIDIA's own nvidia-smi), CPU load
/// and clock, and Windows' record of crashes (blue screens, sudden power-offs, graphics driver resets, game crashes).
///
/// A reading is taken every 15 seconds and also written to <c>health.log</c> on disk, so after a crash or a sudden
/// restart the report still shows what the PC looked like in the minutes before it went down. When the PC comes back
/// from a crash, the parents get one activity line saying what Windows recorded and what the last reading was.
/// Read-only apart from its own log file.
/// </summary>
public sealed class PcHealth(EventQueue events, ILogger<PcHealth> log) : BackgroundService
{
    private static readonly string LogFile = Path.Combine(DeviceConfig.Dir, "health.log");
    private static readonly string CrashSeenFile = Path.Combine(DeviceConfig.Dir, "crash-reported.txt");
    private const int KeepInMemory = 240;            // one hour at 15 s
    private readonly LinkedList<Dictionary<string, object?>> _samples = new();
    private readonly object _gate = new();
    private DateTimeOffset _hotToldAt = DateTimeOffset.MinValue;
    private DateTime _lastGpuResetCheck = DateTime.UtcNow;

    /// <summary>Set by the hub loop: the game (or program) at the front, "" when none. Only for the readings.</summary>
    public static string CurrentGame { get; set; } = "";

    /// <summary>Set by the hub loop: a store game is running, so nothing should flash the screen or eat bandwidth.</summary>
    public static bool GameRunning { get; set; }

    public static string NvidiaSmi
    {
        get
        {
            var sys = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
            if (File.Exists(sys)) return sys;
            var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe");
            return File.Exists(pf) ? pf : "";
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(45), ct);   // let the PC settle after start-up
        try { TellAboutLastCrash(); } catch (Exception ex) { log.LogWarning("crash check: {Msg}", ex.Message); }
        while (!ct.IsCancellationRequested)
        {
            try { Sample(); } catch (Exception ex) { log.LogDebug("health sample: {Msg}", ex.Message); }
            if (DateTime.UtcNow - _lastGpuResetCheck > TimeSpan.FromMinutes(2))
            {
                try { TellAboutGpuResets(); } catch (Exception ex) { log.LogDebug("gpu reset check: {Msg}", ex.Message); }
            }
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
        }
    }

    // --------------------------------------------------------------------------------------------- readings

    private void Sample()
    {
        var s = new Dictionary<string, object?> { ["t"] = DateTimeOffset.UtcNow.ToString("o"), ["game"] = CurrentGame };
        if (GpuNow() is { } gpu)
            foreach (var kv in gpu) s["gpu_" + kv.Key] = kv.Value;
        foreach (var kv in CpuNow()) s["cpu_" + kv.Key] = kv.Value;
        lock (_gate)
        {
            _samples.AddLast(s);
            while (_samples.Count > KeepInMemory) _samples.RemoveFirst();
        }
        AppendToDisk(s);
        WarnIfHot(s);
    }

    private void WarnIfHot(Dictionary<string, object?> s)
    {
        var temp = s.GetValueOrDefault("gpu_temp_c") as double?;
        var reasons = s.GetValueOrDefault("gpu_slowdown") as string ?? "";
        var thermal = reasons.Contains("Thermal", StringComparison.OrdinalIgnoreCase);
        if (temp is not >= 85 && !thermal) return;
        if (DateTimeOffset.Now - _hotToldAt < TimeSpan.FromMinutes(30)) return;
        _hotToldAt = DateTimeOffset.Now;
        var what = thermal ? $"slowing itself down because of heat ({reasons})" : "running hot";
        events.Add("pc_hot", $"Graphics card {what}: {temp:0}°C, fan {s.GetValueOrDefault("gpu_fan_pct")}%{(CurrentGame != "" ? $", while {CurrentGame} was open" : "")}");
        log.LogWarning("graphics card hot: {Temp} C, reasons {Reasons}", temp, reasons);
    }

    public List<Dictionary<string, object?>> RecentSamples(int max)
    {
        lock (_gate) return _samples.Skip(Math.Max(0, _samples.Count - max)).ToList();
    }

    private static void AppendToDisk(Dictionary<string, object?> s)
    {
        try
        {
            File.AppendAllText(LogFile, JsonSerializer.Serialize(s) + "\n");
            var fi = new FileInfo(LogFile);
            if (fi.Length > 3_000_000)
            {
                var keep = File.ReadAllLines(LogFile).TakeLast(8000).ToArray();   // about a day and a half
                File.WriteAllLines(LogFile, keep);
            }
        }
        catch { /* the in-memory readings still work */ }
    }

    /// <summary>Readings written to disk in a time window (UTC), oldest first. Survives restarts and crashes.</summary>
    public static List<JsonElement> DiskSamples(DateTimeOffset from, DateTimeOffset to, int max = 60)
    {
        var list = new List<JsonElement>();
        if (!File.Exists(LogFile)) return list;
        foreach (var line in File.ReadLines(LogFile))
        {
            try
            {
                var e = JsonDocument.Parse(line).RootElement;
                if (!e.TryGetProperty("t", out var t) || !DateTimeOffset.TryParse(t.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) continue;
                if (at >= from && at <= to) list.Add(e);
            }
            catch { /* a torn last line after a crash */ }
        }
        return list.TakeLast(max).ToList();
    }

    private static readonly string[] GpuFields =
        ["name", "driver_version", "temperature.gpu", "fan.speed", "power.draw", "power.limit", "clocks.gr", "clocks.mem", "utilization.gpu", "memory.used", "memory.total", "pstate"];

    /// <summary>One nvidia-smi reading of the first NVIDIA card, or null without one.</summary>
    public static Dictionary<string, object?>? GpuNow()
    {
        var smi = NvidiaSmi;
        if (smi == "") return null;
        // The slowdown reasons field was renamed (throttle -> event) in newer drivers; try the new name, then the old.
        foreach (var reasons in new[] { "clocks_event_reasons.active", "clocks_throttle_reasons.active", "" })
        {
            var fields = reasons == "" ? GpuFields : [.. GpuFields, reasons];
            var (code, output) = Run(smi, $"--query-gpu={string.Join(",", fields)} --format=csv,noheader,nounits", 8000);
            if (code != 0 || output.Contains("Field", StringComparison.OrdinalIgnoreCase) && output.Contains("not a valid", StringComparison.OrdinalIgnoreCase)) continue;
            var first = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (first is null) return null;
            var v = first.Split(',').Select(x => x.Trim()).ToArray();
            if (v.Length < GpuFields.Length) continue;
            var d = new Dictionary<string, object?>
            {
                ["name"] = v[0],
                ["driver"] = v[1],
                ["temp_c"] = Num(v[2]),
                ["fan_pct"] = Num(v[3]),
                ["power_w"] = Num(v[4]),
                ["power_limit_w"] = Num(v[5]),
                ["clock_mhz"] = Num(v[6]),
                ["mem_clock_mhz"] = Num(v[7]),
                ["util_pct"] = Num(v[8]),
                ["vram_used_mb"] = Num(v[9]),
                ["vram_total_mb"] = Num(v[10]),
                ["pstate"] = v[11],
            };
            if (reasons != "" && v.Length > 12) d["slowdown"] = SlowdownWords(v[12]);
            return d;
        }
        return null;
    }

    // The bit mask nvidia-smi gives for why the card is running below its top clock.
    private static string SlowdownWords(string hex)
    {
        try
        {
            var mask = Convert.ToUInt64(hex.Replace("0x", "", StringComparison.OrdinalIgnoreCase), 16);
            var words = new List<string>();
            if ((mask & 0x1) != 0) words.Add("idle");
            if ((mask & 0x4) != 0) words.Add("power cap");
            if ((mask & 0x8) != 0) words.Add("HW slowdown");
            if ((mask & 0x20) != 0) words.Add("SW Thermal");
            if ((mask & 0x40) != 0) words.Add("HW Thermal");
            if ((mask & 0x80) != 0) words.Add("HW power brake");
            return words.Count == 0 ? "none" : string.Join(", ", words);
        }
        catch { return hex; }
    }

    private static double? Num(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    /// <summary>CPU load and clock (as % of its rated speed; well under 100 while busy means it is held back), and the
    /// ACPI thermal zone where the board reports one. Ryzen's own core temperature needs a kernel driver, so it isn't here.</summary>
    public static Dictionary<string, object?> CpuNow()
    {
        var d = new Dictionary<string, object?>();
        try
        {
            using var s = new ManagementObjectSearcher("SELECT PercentProcessorTime, PercentProcessorPerformance FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name='_Total'");
            foreach (ManagementObject mo in s.Get())
            {
                d["load_pct"] = Convert.ToDouble(mo["PercentProcessorTime"]);
                d["perf_pct"] = Convert.ToDouble(mo["PercentProcessorPerformance"]);
            }
        }
        catch { }
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Name, HighPrecisionTemperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation");
            var zones = new List<double>();
            foreach (ManagementObject mo in s.Get())
                zones.Add(Math.Round(Convert.ToDouble(mo["HighPrecisionTemperature"]) / 10.0 - 273.15, 1));
            if (zones.Count > 0) d["board_zone_c"] = zones.Max();
        }
        catch { }
        return d;
    }

    // --------------------------------------------------------------------------------------------- crashes

    private static string Xml14Days(string inner, int days = 14) =>
        $"*[System[({inner}) and TimeCreated[timediff(@SystemTime) <= {(long)days * 24 * 3600 * 1000}]]]";

    private const string SystemCrashQuery =
        "(Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41)" +
        " or (Provider[@Name='EventLog'] and EventID=6008)" +
        " or (Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001)" +
        " or Provider[@Name='Microsoft-Windows-WHEA-Logger']" +
        " or (Provider[@Name='Display'] and EventID=4101)" +
        " or (Provider[@Name='nvlddmkm'] and Level<=3)" +
        " or (Provider[@Name='Microsoft-Windows-Kernel-Processor-Power'] and EventID=37)" +   // firmware held the CPU's speed down
        " or (Provider[@Name='Microsoft-Windows-Kernel-General'] and EventID=1 and Level<=3)" +
        " or (Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=109 or EventID=1074))" +
        " or (Provider[@Name='User32'] and EventID=1074)";

    private const string AppCrashQuery =
        "(Provider[@Name='Application Error'] and EventID=1000)" +
        " or (Provider[@Name='Application Hang'] and EventID=1002)" +
        " or (Provider[@Name='Windows Error Reporting'] and EventID=1001)";

    public static List<object> SystemEvents(int days = 14, int max = 60) => ReadEvents("System", Xml14Days(SystemCrashQuery, days), max);
    public static List<object> AppEvents(int days = 7, int max = 40) => ReadEvents("Application", Xml14Days(AppCrashQuery, days), max);

    private static List<object> ReadEvents(string logName, string xpath, int max)
    {
        var list = new List<object>();
        using var reader = new EventLogReader(new EventLogQuery(logName, PathType.LogName, xpath) { ReverseDirection = true });
        for (var ev = reader.ReadEvent(); ev is not null && list.Count < max; ev = reader.ReadEvent())
            using (ev) list.Add(Describe(ev));
        return list;
    }

    private static object Describe(EventRecord ev)
    {
        string msg;
        try { msg = ev.FormatDescription() ?? ""; } catch { msg = ""; }
        if (msg == "") msg = string.Join(" | ", ev.Properties.Select(p => p.Value?.ToString() ?? "").Take(12));
        msg = msg.Replace("\r", "").Replace("\n\n", "\n");
        if (msg.Length > 600) msg = msg[..600] + "…";
        object? bugcheck = null;
        if (ev.ProviderName == "Microsoft-Windows-Kernel-Power" && ev.Id == 41 && ev.Properties.Count > 0)
        {
            try
            {
                var code = Convert.ToUInt64(ev.Properties[0].Value);
                bugcheck = new { code = $"0x{code:X}", meaning = BugcheckMeaning(code) };
            }
            catch { }
        }
        return new
        {
            at = ev.TimeCreated is { } t ? new DateTimeOffset(t).ToString("o") : "",
            source = ev.ProviderName,
            id = ev.Id,
            level = ev.LevelDisplayNameSafe(),
            record = ev.RecordId,
            bugcheck,
            message = msg,
        };
    }

    /// <summary>Plain words for the blue-screen codes most often seen on gaming PCs.</summary>
    public static string BugcheckMeaning(ulong code) => code switch
    {
        0 => "no blue screen: the power was cut or the PC froze hard and was reset (power supply, overheating, or a hard hang)",
        0x116 => "VIDEO_TDR_FAILURE: the graphics driver stopped responding and couldn't recover (graphics driver or graphics card)",
        0x117 => "VIDEO_TDR_TIMEOUT_DETECTED: the graphics driver stopped responding",
        0x119 => "VIDEO_SCHEDULER_INTERNAL_ERROR (graphics driver)",
        0x10E => "VIDEO_MEMORY_MANAGEMENT_INTERNAL (graphics driver)",
        0x124 => "WHEA_UNCORRECTABLE_ERROR: the hardware reported a fault (CPU, memory speed/EXPO, or heat)",
        0x1A => "MEMORY_MANAGEMENT (memory or a driver)",
        0x50 => "PAGE_FAULT_IN_NONPAGED_AREA (a driver or memory)",
        0x3B => "SYSTEM_SERVICE_EXCEPTION (a driver)",
        0x7E or 0x1000007E => "SYSTEM_THREAD_EXCEPTION_NOT_HANDLED (a driver)",
        0xD1 => "DRIVER_IRQL_NOT_LESS_OR_EQUAL (a driver)",
        0xA => "IRQL_NOT_LESS_OR_EQUAL (a driver or memory)",
        0x133 => "DPC_WATCHDOG_VIOLATION (a driver, often storage or chipset)",
        0x9F => "DRIVER_POWER_STATE_FAILURE (a driver)",
        0xEF => "CRITICAL_PROCESS_DIED",
        0x101 => "CLOCK_WATCHDOG_TIMEOUT (CPU stopped responding: CPU, BIOS or heat)",
        0x139 => "KERNEL_SECURITY_CHECK_FAILURE (a driver or memory)",
        0x19 => "BAD_POOL_HEADER (a driver or memory)",
        _ => "blue screen",
    };

    /// <summary>Crash dump files Windows kept (full blue screens and graphics driver resets).</summary>
    public static List<object> DumpFiles()
    {
        var list = new List<object>();
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var dir in new[] { Path.Combine(win, "Minidump"), Path.Combine(win, "LiveKernelReports") })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*.dmp", SearchOption.AllDirectories)
                         .Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTime).Take(15))
                list.Add(new { file = f.FullName, at = new DateTimeOffset(f.LastWriteTime).ToString("o"), kb = f.Length / 1024 });
        }
        var memDmp = Path.Combine(win, "MEMORY.DMP");
        if (File.Exists(memDmp)) list.Add(new { file = memDmp, at = new DateTimeOffset(File.GetLastWriteTime(memDmp)).ToString("o"), kb = new FileInfo(memDmp).Length / 1024 });
        return list;
    }

    /// <summary>
    /// Once per crash: if this start-up follows a crash or sudden power-off (Kernel-Power 41 / unexpected shutdown
    /// 6008 since a little before this boot), tell the parents what Windows recorded and the last reading before it.
    /// </summary>
    private void TellAboutLastCrash()
    {
        var bootedAt = DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
        var since = (DateTimeOffset.Now - bootedAt).TotalMilliseconds + 15 * 60_000;
        var xpath = $"*[System[((Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41) or (Provider[@Name='EventLog'] and EventID=6008) or (Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001)) and TimeCreated[timediff(@SystemTime) <= {(long)since}]]]";
        using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, xpath) { ReverseDirection = true });
        long newest = 0;
        ulong? code = null;
        DateTimeOffset? lastUp = null;
        string bsod = "";
        var any = false;
        for (var ev = reader.ReadEvent(); ev is not null; ev = reader.ReadEvent())
            using (ev)
            {
                any = true;
                newest = Math.Max(newest, ev.RecordId ?? 0);
                if (ev.ProviderName == "Microsoft-Windows-Kernel-Power" && ev.Id == 41 && ev.Properties.Count > 0)
                    try { code ??= Convert.ToUInt64(ev.Properties[0].Value); } catch { }
                if (ev.ProviderName == "EventLog" && ev.Id == 6008 && ev.Properties.Count >= 2 && lastUp is null)   // newest first: keep the newest
                    try
                    {
                        // "The previous system shutdown at <time> on <date> was unexpected." Strip the direction marks Windows puts in.
                        var raw = $"{ev.Properties[1].Value} {ev.Properties[0].Value}".Replace("\u200e", "").Replace("\u200f", "");
                        if (DateTime.TryParse(raw, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var dt)) lastUp = new DateTimeOffset(dt);
                    }
                    catch { }
                if (ev.ProviderName == "Microsoft-Windows-WER-SystemErrorReporting" && bsod == "")
                    try { bsod = (ev.FormatDescription() ?? "").Split('\n')[0].Trim(); } catch { }
            }
        if (!any) return;
        var seen = 0L;
        try { seen = long.Parse(File.ReadAllText(CrashSeenFile).Trim(), CultureInfo.InvariantCulture); } catch { }
        if (newest <= seen) return;
        try { File.WriteAllText(CrashSeenFile, newest.ToString(CultureInfo.InvariantCulture)); } catch { }

        var why = code is { } c ? (c == 0 ? BugcheckMeaning(0) : $"blue screen 0x{c:X}: {BugcheckMeaning(c)}") : "it shut down unexpectedly";
        if (bsod != "" && code is null or 0) why += $" ({bsod})";
        var before = DiskSamples(bootedAt - TimeSpan.FromHours(3), bootedAt, 40);
        var last = "";
        if (before.Count > 0)
        {
            double Max(string key) => before.Select(e => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0).Max();
            var tail = before[^1];
            var game = tail.TryGetProperty("game", out var g) ? g.GetString() ?? "" : "";
            last = $" In the last minutes before it: graphics card up to {Max("gpu_temp_c"):0}°C, fan up to {Max("gpu_fan_pct"):0}%, {Max("gpu_power_w"):0} W{(game != "" ? $", {game} open" : "")}.";
        }
        var when = lastUp is { } lu ? $" at {lu:h:mm tt}" : "";
        var mem = MemoryAboveRating();
        if (mem != "") last += $" Note: {mem}";
        events.Add("pc_crash", $"The PC went down{when} without shutting down properly: {why}.{last}");
        log.LogWarning("previous start ended in a crash: {Why}", why);
    }

    /// <summary>Graphics driver resets (the screen goes black and comes back, or the game closes) since the last look.</summary>
    private void TellAboutGpuResets()
    {
        var ms = (long)(DateTime.UtcNow - _lastGpuResetCheck).TotalMilliseconds + 5000;
        _lastGpuResetCheck = DateTime.UtcNow;
        var xpath = $"*[System[((Provider[@Name='Display'] and EventID=4101) or (Provider[@Name='nvlddmkm'] and Level<=2)) and TimeCreated[timediff(@SystemTime) <= {ms}]]]";
        using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, xpath));
        var n = 0;
        for (var ev = reader.ReadEvent(); ev is not null; ev = reader.ReadEvent()) using (ev) n++;
        if (n == 0) return;
        var s = RecentSamples(1).FirstOrDefault();
        events.Add("gpu_reset", $"The graphics driver stopped responding and was restarted by Windows ({n} time{(n == 1 ? "" : "s")})" +
            (s?.GetValueOrDefault("gpu_temp_c") is double t ? $"; graphics card at {t:0}°C" : "") + (CurrentGame != "" ? $", while {CurrentGame} was open" : ""));
    }

    // --------------------------------------------------------------------------------------------- hardware and drivers

    public static object Hardware() => new
    {
        cpu = Wmi("SELECT Name, MaxClockSpeed, NumberOfCores FROM Win32_Processor"),
        graphics = Wmi("SELECT Name, DriverVersion, DriverDate, PNPDeviceID, Status FROM Win32_VideoController"),
        board = Wmi("SELECT Manufacturer, Product, Version FROM Win32_BaseBoard"),
        bios = Wmi("SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS"),
        memory = Wmi("SELECT Capacity, Speed, ConfiguredClockSpeed, Manufacturer, PartNumber FROM Win32_PhysicalMemory"),
        system = Wmi("SELECT Manufacturer, Model, TotalPhysicalMemory FROM Win32_ComputerSystem"),
    };

    /// <summary>AMD (chipset) and NVIDIA drivers installed, with versions and dates.</summary>
    public static List<Dictionary<string, object?>> KeyDrivers() =>
        Wmi("SELECT DeviceName, DriverVersion, DriverDate, DeviceClass, Manufacturer FROM Win32_PnPSignedDriver " +
            "WHERE Manufacturer LIKE '%AMD%' OR Manufacturer LIKE '%Advanced Micro%' OR Manufacturer LIKE '%NVIDIA%' OR Manufacturer LIKE '%Realtek%' OR Manufacturer LIKE '%Intel%' OR Manufacturer LIKE '%MediaTek%'", 60);

    /// <summary>Devices Windows has no working driver for (yellow marks in Device Manager).</summary>
    public static List<Dictionary<string, object?>> ProblemDevices() =>
        Wmi("SELECT Name, PNPDeviceID, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0", 30);

    public static List<Dictionary<string, object?>> Wmi(string query, int max = 20)
    {
        var list = new List<Dictionary<string, object?>>();
        using var s = new ManagementObjectSearcher(query);
        foreach (ManagementObject mo in s.Get())
        {
            if (list.Count >= max) break;
            var d = new Dictionary<string, object?>();
            foreach (var p in mo.Properties)
            {
                var v = p.Value;
                if (v is string str && str.Length == 25 && str[14] == '.' && (p.Name.EndsWith("Date", StringComparison.Ordinal)))
                    try { v = ManagementDateTimeConverter.ToDateTime(str).ToString("yyyy-MM-dd"); } catch { }
                d[p.Name] = v;
            }
            list.Add(d);
        }
        return list;
    }

    /// <summary>"" when every memory stick runs at or below its rated speed; otherwise a plain sentence saying which don't.
    /// A stick pushed past its rating (EXPO/XMP or a board's auto overclock, or mixed sticks) is a classic cause of
    /// freezes and of PCs that hang on restart.</summary>
    public static string MemoryAboveRating()
    {
        try
        {
            var over = Wmi("SELECT Speed, ConfiguredClockSpeed, PartNumber FROM Win32_PhysicalMemory")
                .Where(m => Convert.ToInt32(m.GetValueOrDefault("ConfiguredClockSpeed") ?? 0) > Convert.ToInt32(m.GetValueOrDefault("Speed") ?? 0) && Convert.ToInt32(m.GetValueOrDefault("Speed") ?? 0) > 0)
                .Select(m => $"{(m.GetValueOrDefault("PartNumber") as string ?? "").Trim()} rated {m["Speed"]} runs at {m["ConfiguredClockSpeed"]}")
                .ToList();
            return over.Count == 0 ? "" : $"memory runs faster than it is rated for ({string.Join("; ", over)}). Setting it to its rated speed in the BIOS often stops freezes.";
        }
        catch { return ""; }
    }

    public static string PowerPlan() => Run("powercfg.exe", "/getactivescheme", 5000).Output.Trim();

    public static (int Code, string Output) Run(string exe, string args, int timeoutMs)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return (-1, "timed out"); }
        return (p.ExitCode, outTask.Result + errTask.Result);
    }
}

internal static class EventRecordExtensions
{
    public static string LevelDisplayNameSafe(this EventRecord ev)
    {
        try { return ev.LevelDisplayName ?? ev.Level?.ToString() ?? ""; }
        catch { return ev.Level?.ToString() ?? ""; }
    }
}
