using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// The overnight hardware test a parent starts from the hub (command <c>hwtest</c>, arg quick / full / long; <c>hwtest_stop</c>
/// ends it). It runs benchmarks, then long stress runs of the CPU, the memory, the graphics card and its memory, then CPU
/// and graphics card together, each checking its own arithmetic, while it reads temperatures, fan, power and clocks every
/// 5 seconds. Each part ends pass / warn / fail with plain reasons, and the whole report goes to the hub as it goes.
/// It survives the helper restarting (an update, or the PC itself crashing and starting again): the run carries on from
/// the next part, and a crash counts against the part that was running.
/// </summary>
public sealed class HardwareTest(HttpClient http, ILogger<HardwareTest> log) : BackgroundService
{
    /// <summary>True while a test runs: updates (the helper's own, drivers) wait, so they don't spoil a result.</summary>
    public static volatile bool Running;

    private static readonly string StateFile = Path.Combine(DeviceConfig.Dir, "hwtest.json");
    private static readonly string WorkDir = Path.Combine(DeviceConfig.Dir, "hwtest");
    private readonly object _gate = new();
    private CancellationTokenSource? _stop;
    private JsonObject? _report;
    private static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    // name, title, minutes at "full" (stress parts scale with the plan; benchmarks don't)
    private static readonly (string Name, string Title, double Minutes, bool Scales)[] Parts =
    [
        ("idle", "Resting temperatures", 3, false),
        ("cpubench", "CPU speed", 1, false),
        ("membench", "Memory speed", 1, false),
        ("gpubench", "Graphics card speed", 1.5, false),
        ("cpu", "CPU stress", 30, true),
        ("ram", "Memory check", 30, true),
        ("gpu", "Graphics card stress", 30, true),
        ("vram", "Video memory check", 10, true),
        ("combined", "CPU and graphics card together", 20, true),
        ("cooldown", "Cooling down", 5, false),
    ];

    public static double Scale(string plan) => plan switch { "quick" => 0.1, "long" => 3, _ => 1 };

    // ------------------------------------------------------------------------------------------------ commands

    public string Start(string plan, string by)
    {
        plan = plan is "quick" or "long" ? plan : "full";
        lock (_gate)
        {
            if (Running) return "a hardware test is already running";
            var now = DateTimeOffset.Now;
            var minutes = Parts.Sum(p => p.Scales ? p.Minutes * Scale(plan) : p.Minutes);
            _report = new JsonObject
            {
                ["plan"] = plan,
                ["started_by"] = by,
                ["started_at"] = now.ToString("o"),
                ["expected_end"] = now.AddMinutes(minutes + 4).ToString("o"),
                ["state"] = "running",
                ["computer"] = Environment.MachineName,
                ["parts"] = new JsonArray(Parts.Select(p => (JsonNode)new JsonObject
                {
                    ["name"] = p.Name, ["title"] = p.Title, ["minutes"] = Math.Round(p.Scales ? p.Minutes * Scale(plan) : p.Minutes, 1), ["state"] = "waiting",
                }).ToArray()),
                ["samples"] = new JsonArray(),
                ["restarts"] = 0,
            };
            Save();
            Begin();
        }
        return $"started the {plan} test (about {Math.Round(Parts.Sum(p => p.Scales ? p.Minutes * Scale(plan) : p.Minutes) / 60, 1)} h)";
    }

    public string Stop(string by)
    {
        lock (_gate)
        {
            if (!Running || _stop is null) return "no hardware test is running";
            _report!["stopped_by"] = by;
            _stop.Cancel();
        }
        return "stopping";
    }

    private void Begin()
    {
        Running = true;
        _stop = new CancellationTokenSource();
        var ct = _stop.Token;
        _ = Task.Run(() => RunAsync(ct));
    }

    /// <summary>At helper start: carry on with a test the helper (or the whole PC) was stopped in the middle of.</summary>
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(30), ct);
        try
        {
            if (!File.Exists(StateFile)) return;
            var r = JsonNode.Parse(File.ReadAllText(StateFile))?.AsObject();
            if (r is null || r["state"]?.GetValue<string>() != "running") return;
            lock (_gate)
            {
                _report = r;
                var restarts = (r["restarts"]?.GetValue<int>() ?? 0) + 1;
                r["restarts"] = restarts;
                var lastSample = r["last_sample_at"]?.GetValue<string>();
                var booted = DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
                var pcRestarted = lastSample is not null && DateTimeOffset.TryParse(lastSample, out var ls) && booted > ls;
                var cut = Parts.FirstOrDefault(p => PartState(p.Name) == "running").Name;
                if (cut is not null)
                {
                    var part = Part(cut)!;
                    var deliberate = pcRestarted && DeliberateRestartSince(DateTimeOffset.Parse(r["started_at"]!.GetValue<string>()));
                    if (pcRestarted && !deliberate)
                    {
                        Finish(part, "fail", [$"The PC restarted by itself during this part (at about {Local(lastSample!)}). That is a crash: see the Windows records below."]);
                        part["crash_records"] = Records(DateTimeOffset.Parse(part["started_at"]!.GetValue<string>()).AddMinutes(-1));
                    }
                    else
                        Finish(part, "skipped", [pcRestarted ? "The PC was restarted on purpose during this part." : "The helper restarted (an update) during this part; it was not finished."]);
                }
                if (restarts > 3) { Close("stopped", "Stopped after the PC restarted 3 times."); return; }
                Save();
                Begin();
            }
            log.LogInformation("hardware test carries on after a restart");
        }
        catch (Exception ex) { log.LogWarning("hardware test resume: {Msg}", ex.Message); }
    }

    // ------------------------------------------------------------------------------------------------ the run

    private async Task RunAsync(CancellationToken ct)
    {
        using var awake = PowerSettings.StayAwake("Kids PC hardware test");
        using var sampler = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sampling = Task.Run(() => SampleLoopAsync(sampler.Token));
        try
        {
            Directory.CreateDirectory(WorkDir);
            if (_report!["inventory"] is null)
            {
                await PrepareSensorsAsync(ct);
                lock (_gate) _report["inventory"] = JsonSerializer.SerializeToNode(Inventory(), Snake);
                await SendAsync(ct);
            }
            var plan = _report["plan"]!.GetValue<string>();
            foreach (var p in Parts)
            {
                if (PartState(p.Name) != "waiting") continue;
                ct.ThrowIfCancellationRequested();
                var part = Part(p.Name)!;
                var seconds = (p.Scales ? p.Minutes * Scale(plan) : p.Minutes) * 60;
                lock (_gate) { part["state"] = "running"; part["started_at"] = DateTimeOffset.Now.ToString("o"); _report["current"] = p.Name; Save(); }
                await SendAsync(ct);
                log.LogInformation("hardware test: {Part} for {Seconds:0} s", p.Name, seconds);
                var results = new JsonObject();
                switch (p.Name)
                {
                    case "idle":
                    case "cooldown":
                        await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
                        break;
                    case "combined":
                        var cpu = Worker("cpu", seconds, ct);
                        var gpu = Worker("gpu", seconds, ct);
                        results["cpu"] = await cpu;
                        results["gpu"] = await gpu;
                        break;
                    default:
                        results[p.Name] = await Worker(p.Name, seconds, ct);
                        break;
                }
                lock (_gate)
                {
                    part["result"] = results;
                    var (state, reasons) = Judge(p.Name, part, results);
                    Finish(part, state, reasons);
                    Save();
                }
                await SendAsync(ct);
            }
            lock (_gate) Close("done", null);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                foreach (var p in Parts.Where(p => PartState(p.Name) == "running")) Finish(Part(p.Name)!, "skipped", ["Stopped before the end."]);
                Close("stopped", $"Stopped by {_report!["stopped_by"]?.GetValue<string>() ?? "the helper"}.");
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "hardware test failed");
            lock (_gate) Close("error", $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            sampler.Cancel();
            try { await sampling; } catch { }
            Running = false;
            try { await SendAsync(CancellationToken.None); } catch (Exception ex) { log.LogWarning("hardware test report: {Msg}", ex.Message); }
        }
    }

    private void Close(string state, string? note)
    {
        _report!["state"] = state;
        _report["ended_at"] = DateTimeOffset.Now.ToString("o");
        _report.Remove("current");
        if (note is not null) _report["note"] = note;
        var states = Parts.Select(p => PartState(p.Name)).ToList();
        _report["verdict"] = states.Contains("fail") ? "fail" : states.Contains("warn") || states.Contains("error") ? "warn" : states.All(s => s == "pass") ? "pass" : "incomplete";
        Save();
        Running = false;
    }

    // ------------------------------------------------------------------------------------------------ workers

    /// <summary>Runs one stress kind in a child process and returns its JSON. The graphics card's kinds try the helper's
    /// own (service) session first and, if NVIDIA's library won't start there, the session at the screen.</summary>
    private async Task<JsonNode?> Worker(string kind, double seconds, CancellationToken ct)
    {
        var res = await WorkerIn(kind, seconds, atScreen: false, ct);
        if (kind is "gpu" or "gpubench" or "vram" && res?["error"]?.GetValue<string>() is { } err && err.Contains("cu", StringComparison.Ordinal))
        {
            log.LogInformation("graphics card test from the service session failed ({Err}); trying the screen's session", err);
            var again = await WorkerIn(kind, seconds, atScreen: true, ct);
            if (again is not null && again["error"] is null) { again["ran_at_screen"] = true; return again; }
            if (again?["error"] is not null) res!["error_at_screen"] = again["error"]!.GetValue<string>();
        }
        return res;
    }

    private async Task<JsonNode?> WorkerIn(string kind, double seconds, bool atScreen, CancellationToken ct)
    {
        var outFile = Path.Combine(WorkDir, $"{kind}.json");
        try { File.Delete(outFile); } catch { }
        var exe = Environment.ProcessPath!;
        var args = $"stress {kind} {seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)} \"{outFile}\"";
        Process proc;
        if (atScreen) proc = Process.GetProcessById(ScreenSession.Start(exe, args));
        else proc = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true })!;
        using var p = proc;
        var limit = TimeSpan.FromSeconds(seconds + 300);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(limit);
            await p.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            ct.ThrowIfCancellationRequested();
            return new JsonObject { ["error"] = $"did not finish within {limit.TotalMinutes:0} minutes" };
        }
        try { return JsonNode.Parse(File.ReadAllText(outFile)); }
        catch (Exception ex) { return new JsonObject { ["error"] = $"no result (exit {p.ExitCode}): {ex.Message}" }; }
    }

    // ------------------------------------------------------------------------------------------------ judging

    private (string State, List<string> Reasons) Judge(string name, JsonObject part, JsonObject results)
    {
        var fail = new List<string>(); var warn = new List<string>(); var good = new List<string>();
        var inv = _report!["inventory"];
        foreach (var (kind, r) in results)
        {
            if (r is null) continue;
            if (r["error"]?.GetValue<string>() is { } err) { warn.Add($"Could not run the {kind} test: {err}"); continue; }
            var errors = r["errors"]?.GetValue<long>() ?? 0;
            if (errors > 0) fail.Add($"{Plain(kind)} made {errors:N0} calculation error{(errors == 1 ? "" : "s")} (first: {r["first_error"]}). Healthy hardware makes none.");
            else if (r["errors"] is not null) good.Add($"{Plain(kind)}: no calculation errors");
        }
        // Speed against what the part should manage.
        if (results["gpubench"] is JsonObject gb && gb["error"] is null)
        {
            var tf = gb["tflops"]?.GetValue<double>() ?? 0; var bw = gb["vram_gbs"]?.GetValue<double>() ?? 0;
            var gpuName = gb["gpu"]?.GetValue<string>() ?? "";
            var spec = GpuSpec(gpuName);
            if (spec is { } s)
            {
                good.Add($"{gpuName}: {tf:0.0} TFLOPS ({tf / s.Tflops:P0} of its {s.Tflops} spec), video memory {bw:0} GB/s");
                if (tf < s.Tflops * 0.6) warn.Add($"The card's arithmetic speed is low for a {gpuName} ({tf:0.0} of {s.Tflops} TFLOPS).");
            }
            else good.Add($"{gpuName}: {tf:0.0} TFLOPS, video memory {bw:0} GB/s");
        }
        if (results["cpubench"] is JsonObject cb && cb["error"] is null)
            good.Add($"CPU score {cb["single_score"]} on one core, {cb["multi_score"]} on all {cb["threads"]} threads ({cb["scaling"]}x)");
        if (results["membench"] is JsonObject mb && mb["error"] is null)
        {
            var multi = mb["multi_gbs"]?.GetValue<double>() ?? 0;
            good.Add($"Memory copies at {multi:0} GB/s");
            if (multi is > 0 and < 30) warn.Add($"Memory is slow ({multi:0} GB/s): it may be running on one channel or at a low speed.");
        }
        // Heat, from this part's readings.
        var t = Temps(part);
        part["temps"] = JsonSerializer.SerializeToNode(t, Snake);
        if (t.GpuMax is { } g)
        {
            if (g >= 88) fail.Add($"Graphics card reached {g:0}°C: too hot.");
            else if (g >= 83) warn.Add($"Graphics card reached {g:0}°C: warm; check its airflow.");
            else good.Add($"Graphics card peaked at {g:0}°C");
        }
        if (t.CpuMax is { } c)
        {
            if (c >= 95) fail.Add($"CPU reached {c:0}°C, its limit: it is slowing itself down. Check the CPU cooler.");
            else if (c >= 90) warn.Add($"CPU reached {c:0}°C: hot; check the CPU cooler.");
            else good.Add($"CPU peaked at {c:0}°C");
        }
        if (t.Slowdown.Any(r => r.Contains("Thermal") || r.Contains("HW slowdown") || r.Contains("power brake")))
            (t.Slowdown.Any(r => r.Contains("HW")) ? fail : warn).Add($"The graphics card slowed itself down: {string.Join(", ", t.Slowdown)}.");
        // Anything Windows recorded while it ran: hardware errors, driver resets, crashes.
        var since = DateTimeOffset.Parse(part["started_at"]!.GetValue<string>());
        var records = Records(since);
        if (records.Count > 0)
        {
            part["windows_records"] = records;
            var whea = records.Count(r => r?["source"]?.GetValue<string>()?.Contains("WHEA") == true);
            var resets = records.Count(r => r?["source"]?.GetValue<string>() is "Display" or "nvlddmkm");
            if (whea > 0) fail.Add($"Windows logged {whea} hardware error{(whea == 1 ? "" : "s")} (WHEA) during this part.");
            if (resets > 0) fail.Add($"The graphics driver stopped responding {resets} time{(resets == 1 ? "" : "s")} during this part.");
        }
        var state = fail.Count > 0 ? "fail" : warn.Count > 0 ? "warn" : "pass";
        return (state, [.. fail, .. warn, .. good]);
    }

    private static string Plain(string kind) => kind switch
    {
        "cpu" => "The CPU", "ram" => "Memory", "gpu" => "The graphics card", "vram" => "Video memory", _ => kind,
    };

    /// <summary>Published FP32 TFLOPS (boost clock) of the cards these PCs might have.</summary>
    private static (double Tflops, int Cores)? GpuSpec(string name) => name switch
    {
        _ when name.Contains("5060 Ti", StringComparison.OrdinalIgnoreCase) => (23.7, 4608),
        _ when name.Contains("5060", StringComparison.OrdinalIgnoreCase) => (19.2, 3840),
        _ when name.Contains("5070 Ti", StringComparison.OrdinalIgnoreCase) => (43.9, 8960),
        _ when name.Contains("5070", StringComparison.OrdinalIgnoreCase) => (30.9, 6144),
        _ => null,
    };

    private void Finish(JsonObject part, string state, List<string> reasons)
    {
        part["state"] = state;
        part["ended_at"] = DateTimeOffset.Now.ToString("o");
        part["reasons"] = new JsonArray(reasons.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());
        if (part["temps"] is null) part["temps"] = JsonSerializer.SerializeToNode(Temps(part), Snake);
    }

    private sealed record TempSummary(double? GpuMax, double? GpuAvg, double? CpuMax, double? CpuAvg, double? FanMax, double? PowerMax, double? GpuClockMin, double? GpuClockAvg, List<string> Slowdown);

    private TempSummary Temps(JsonObject part)
    {
        var from = part["started_at"]?.GetValue<string>() ?? "";
        var to = part["ended_at"]?.GetValue<string>() ?? "9999";
        var s = _report!["samples"]!.AsArray().OfType<JsonObject>()
            .Where(x => string.CompareOrdinal(x["t"]!.GetValue<string>(), from) >= 0 && string.CompareOrdinal(x["t"]!.GetValue<string>(), to) <= 0).ToList();
        double? Max(string k) => s.Select(x => x[k]?.GetValue<double>()).Where(v => v is not null).Max();
        double? Avg(string k) { var vals = s.Select(x => x[k]?.GetValue<double>()).Where(v => v is not null).ToList(); return vals.Count == 0 ? null : Math.Round(vals.Average()!.Value, 1); }
        double? Min(string k) => s.Select(x => x[k]?.GetValue<double>()).Where(v => v is not null).Min();
        var slow = s.Select(x => x["gpu_slowdown"]?.GetValue<string>() ?? "").SelectMany(x => x.Split(", ")).Where(x => x is not ("" or "none" or "idle")).Distinct().ToList();
        return new(Max("gpu_temp"), Avg("gpu_temp"), Max("cpu_temp"), Avg("cpu_temp"), Max("gpu_fan"), Max("gpu_power"), Min("gpu_clock"), Avg("gpu_clock"), slow);
    }

    // ------------------------------------------------------------------------------------------------ readings

    private async Task SampleLoopAsync(CancellationToken ct)
    {
        var lastSend = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var s = new JsonObject { ["t"] = DateTimeOffset.Now.ToString("o") };
                lock (_gate) if (_report?["current"] is { } cur) s["part"] = cur.GetValue<string>();
                if (PcHealth.GpuNow() is { } g)
                {
                    s["gpu_temp"] = g.GetValueOrDefault("temp_c") as double?;
                    s["gpu_fan"] = g.GetValueOrDefault("fan_pct") as double?;
                    s["gpu_power"] = g.GetValueOrDefault("power_w") as double?;
                    s["gpu_clock"] = g.GetValueOrDefault("clock_mhz") as double?;
                    s["gpu_util"] = g.GetValueOrDefault("util_pct") as double?;
                    s["gpu_slowdown"] = g.GetValueOrDefault("slowdown") as string;
                }
                var c = PcHealth.CpuNow();
                s["cpu_load"] = c.GetValueOrDefault("load_pct") as double?;
                s["cpu_perf"] = c.GetValueOrDefault("perf_pct") as double?;
                s["cpu_temp"] = CpuTemp.Now();
                s["board_temp"] = c.GetValueOrDefault("board_zone_c") as double?;
                lock (_gate)
                {
                    var arr = _report!["samples"]!.AsArray();
                    arr.Add(s);
                    // Keep the whole night readable: past 2,000 readings, drop every other old one.
                    if (arr.Count > 2000) for (var i = 1000; i >= 0; i -= 2) arr.RemoveAt(i);
                    _report["last_sample_at"] = s["t"]!.GetValue<string>();
                    _report["now"] = s.DeepClone();
                    Save();
                }
                if (DateTime.UtcNow - lastSend > TimeSpan.FromMinutes(1)) { lastSend = DateTime.UtcNow; await SendAsync(ct); }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { log.LogDebug("hardware test sample: {Msg}", ex.Message); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task PrepareSensorsAsync(CancellationToken ct)
    {
        string how;
        try
        {
            using var web = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            how = await CpuTemp.EnsureDriverAsync(web, ct);
        }
        catch (Exception ex) { how = $"PawnIO install failed: {ex.Message}"; }
        var first = CpuTemp.Now();
        lock (_gate) _report!["cpu_sensor"] = $"{how}; reading: {(first is null ? CpuTemp.Status : $"{first}°C")}";
        log.LogInformation("CPU temperature sensor: {How}, {Status}", how, CpuTemp.Status);
    }

    private static object Inventory()
    {
        var (total, free) = StressWorker.PhysicalMemory();
        object Try(Func<object?> f) { try { return f() ?? ""; } catch (Exception ex) { return $"(failed: {ex.Message})"; } }
        return new
        {
            hardware = Try(PcHealth.Hardware),
            memory_slots = Try(() => PcHealth.Wmi("SELECT BankLabel, DeviceLocator, Capacity, Speed, ConfiguredClockSpeed, PartNumber FROM Win32_PhysicalMemory")),
            memory_gb = Math.Round(total / 1e9, 1),
            memory_free_gb = Math.Round(free / 1e9, 1),
            graphics = Try(() => PcHealth.NvidiaSmi is { Length: > 0 } smi
                ? PcHealth.Run(smi, "--query-gpu=name,memory.total,driver_version,vbios_version,pcie.link.gen.max,pcie.link.width.max,power.limit,power.max_limit,temperature.gpu --format=csv", 8000).Output.Trim()
                : "no nvidia-smi"),
            disks = Try(() => Storage("SELECT FriendlyName, MediaType, BusType, HealthStatus, Size FROM MSFT_PhysicalDisk")),
            disk_reliability = Try(() => Storage("SELECT DeviceId, Temperature, TemperatureMax, Wear, ReadErrorsUncorrected, WriteErrorsUncorrected, PowerOnHours FROM MSFT_StorageReliabilityCounter")),
            power_plan = Try(PcHealth.PowerPlan),
            threads = Environment.ProcessorCount,
        };
    }

    /// <summary>The SSD's own health numbers (temperature, wear, uncorrected errors) from Windows' storage namespace.</summary>
    private static object Storage(string query)
    {
        var list = new List<Dictionary<string, object?>>();
        var scope = new System.Management.ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
        using var s = new System.Management.ManagementObjectSearcher(scope, new System.Management.ObjectQuery(query));
        foreach (System.Management.ManagementObject mo in s.Get())
            list.Add(mo.Properties.Cast<System.Management.PropertyData>().ToDictionary(p => p.Name, p => (object?)p.Value));
        return list;
    }

    /// <summary>Windows' own records since a time: hardware errors, crashes, graphics driver resets.</summary>
    private static JsonArray Records(DateTimeOffset since)
    {
        var arr = new JsonArray();
        try
        {
            var q = "*[System[(Provider[@Name='Microsoft-Windows-WHEA-Logger'] or (Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41)" +
                    " or (Provider[@Name='EventLog'] and EventID=6008) or (Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001)" +
                    " or (Provider[@Name='Display'] and EventID=4101) or (Provider[@Name='nvlddmkm'] and Level<=3))" +
                    $" and TimeCreated[@SystemTime>='{since.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}']]]";
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, q));
            for (var ev = reader.ReadEvent(); ev is not null && arr.Count < 30; ev = reader.ReadEvent())
                using (ev)
                {
                    string msg;
                    try { msg = ev.FormatDescription() ?? ""; } catch { msg = ""; }
                    if (msg.Length > 400) msg = msg[..400] + "…";
                    arr.Add(new JsonObject
                    {
                        ["at"] = ev.TimeCreated is { } t ? new DateTimeOffset(t).ToString("o") : "",
                        ["source"] = ev.ProviderName, ["id"] = ev.Id, ["message"] = msg.Replace("\r", ""),
                    });
                }
        }
        catch (Exception ex) { arr.Add(new JsonObject { ["source"] = "(could not read)", ["message"] = ex.Message }); }
        return arr;
    }

    /// <summary>A restart someone asked for (Windows Update, a parent's Restart button, the power menu) leaves a 1074.</summary>
    private static bool DeliberateRestartSince(DateTimeOffset since)
    {
        try
        {
            var q = $"*[System[Provider[@Name='User32'] and EventID=1074 and TimeCreated[@SystemTime>='{since.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}']]]";
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, q));
            using var ev = reader.ReadEvent();
            return ev is not null;
        }
        catch { return false; }
    }

    // ------------------------------------------------------------------------------------------------ state

    private string PartState(string name) => Part(name)?["state"]?.GetValue<string>() ?? "waiting";

    private JsonObject? Part(string name) =>
        _report?["parts"]?.AsArray().OfType<JsonObject>().FirstOrDefault(p => p["name"]?.GetValue<string>() == name);

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(DeviceConfig.Dir);
            var tmp = StateFile + ".tmp";
            File.WriteAllText(tmp, _report!.ToJsonString());
            File.Move(tmp, StateFile, true);
        }
        catch { }
    }

    private async Task SendAsync(CancellationToken ct)
    {
        string body;
        lock (_gate) body = _report?.ToJsonString() ?? "";
        if (body == "") return;
        try
        {
            using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            var r = await http.PostAsync("/api/device/hwtest", content, ct);
            if (!r.IsSuccessStatusCode) log.LogWarning("hardware test report: hub answered {Status}", (int)r.StatusCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogDebug("hardware test report: {Msg}", ex.Message); }
    }

    private static string Local(string iso) => DateTimeOffset.TryParse(iso, out var t) ? t.ToLocalTime().ToString("h:mm tt") : iso;
}

/// <summary>Starts a program as SYSTEM in the session at the screen (where a game would run), hidden.</summary>
internal static class ScreenSession
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb; public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attrs, int impersonation, int type, out IntPtr newToken);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SetTokenInformation(IntPtr token, int cls, ref uint value, int length);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUser(IntPtr token, string? app, System.Text.StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string? dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    public static int Start(string exe, string args)
    {
        const uint TOKEN_ALL_ACCESS = 0xF01FF;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ALL_ACCESS, out var own)) throw new Win32Exception(Marshal.GetLastWin32Error());
        IntPtr dup = IntPtr.Zero;
        try
        {
            if (!DuplicateTokenEx(own, TOKEN_ALL_ACCESS, IntPtr.Zero, 2 /* impersonation */, 1 /* primary */, out dup)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var session = Sessions.ConsoleSessionId;
            if (!SetTokenInformation(dup, 12 /* TokenSessionId */, ref session, 4)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = @"winsta0\default" };
            var cmd = new System.Text.StringBuilder($"\"{exe}\" {args}");
            const uint CREATE_NO_WINDOW = 0x08000000;
            if (!CreateProcessAsUser(dup, exe, cmd, IntPtr.Zero, IntPtr.Zero, false, CREATE_NO_WINDOW, IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out var pi))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return pi.dwProcessId;
        }
        finally
        {
            if (dup != IntPtr.Zero) CloseHandle(dup);
            CloseHandle(own);
        }
    }
}
