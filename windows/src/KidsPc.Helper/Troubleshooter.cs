using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// Troubleshooting access (hub: fix.py). While a parent has it switched on for this PC, asks the hub every two seconds for
/// a job, runs it and sends back what it printed: a PowerShell script as SYSTEM ("admin") or in the kid's signed-in account
/// ("kid"), or a picture of his screen ("screen"). Off, it does nothing at all. The hub decides who may queue jobs, and
/// keeps the log; this side never listens for connections.
///
/// Jobs run beside the time limits and lockdown, never in their loop, so a slow script can't hold those up.
/// </summary>
public sealed class Troubleshooter(HttpClient http, DeviceConfig cfg, StateCache cache, ILogger<Troubleshooter> log) : BackgroundService
{
    private const int MaxOutput = 200_000;
    private const int MaxPicture = 4_000_000;
    // Admin-only, like the rest of this folder: what a script prints may be private.
    private static readonly string Dir = Path.Combine(DeviceConfig.Dir, "fix");

    private static readonly ConcurrentDictionary<int, byte> Own = new();

    /// <summary>A program started here, in the kid's session: the lockdown closes PowerShell there, but not this one.</summary>
    public static bool Started(int pid) => Own.ContainsKey(pid);

    private sealed record Job(int Id, string Who, string Script, int Timeout);
    private sealed record Next(bool On, Job? Job);
    private sealed record Outcome(bool Ok, int? ExitCode, string Output, byte[]? Picture = null);

    private bool SwitchedOn => cache.Rules?.Fix == true;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var pause = TimeSpan.FromSeconds(2);
            if (SwitchedOn)
            {
                try
                {
                    var next = await http.GetFromJsonAsync<Next>($"/api/device/fix/next?computer={Uri.EscapeDataString(Environment.MachineName)}", Json.Options, ct);
                    if (next?.Job is { } job)
                    {
                        log.LogInformation("troubleshooting job {Id} ({Who}) started", job.Id, job.Who);
                        var outcome = await RunAsync(job, ct);
                        log.LogInformation("troubleshooting job {Id}: exit {Code}", job.Id, outcome.ExitCode);
                        await SendAsync(job.Id, outcome, ct);
                        pause = TimeSpan.Zero;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    log.LogWarning("troubleshooting: {Msg}", ex.Message);
                    pause = TimeSpan.FromSeconds(10);
                }
            }
            await Task.Delay(pause, ct);
        }
    }

    private async Task SendAsync(int id, Outcome o, CancellationToken ct)
    {
        var body = new { ok = o.Ok, exit_code = o.ExitCode, output = o.Output, picture = o.Picture is { } p ? Convert.ToBase64String(p) : "" };
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var r = await http.PostAsJsonAsync($"/api/device/fix/{id}", body, ct);
                if (!r.IsSuccessStatusCode) log.LogWarning("hub refused the result of job {Id}: {Code}", id, (int)r.StatusCode);
                if ((int)r.StatusCode < 500) return;
            }
            catch (Exception ex) when (attempt < 10 && !ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
            {
                // The job may have restarted the network: try again for a while.
            }
            if (attempt >= 10) return;
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    private async Task<Outcome> RunAsync(Job job, CancellationToken ct)
    {
        uint? session = null;
        if (job.Who != "admin")
        {
            if (!Sessions.KidIsAtConsole(cfg.KidUser))
            {
                var there = Sessions.ConsoleUser() is { Length: > 0 } u ? u : "nobody";
                return new(false, null, $"Nobody is signed in as {cfg.KidUser} at the screen (there now: {there}).");
            }
            session = Sessions.ConsoleSessionId;
        }
        Directory.CreateDirectory(Dir);
        var file = Path.Combine(Dir, $"job-{job.Id}.out");
        try
        {
            var (exe, args) = job.Who == "screen"
                ? (Environment.ProcessPath!, "screen")
                : (Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                   "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -OutputFormat Text -EncodedCommand " + Encode(job.Script));
            var (code, note) = await RunProcess(session, exe, args, file, TimeSpan.FromSeconds(job.Timeout), ct);
            var printed = await ReadAsync(file, ct);
            if (job.Who == "screen" && code == 0)
                return printed.Length is > 0 and <= MaxPicture ? new(true, 0, "", printed) : new(false, 0, $"The picture was {printed.Length} bytes.");
            var text = Clip(Encoding.UTF8.GetString(printed).TrimStart('\uFEFF').TrimEnd());
            return new(code == 0 && note == "", code, note == "" ? text : $"{text}\n({note})".TrimStart());
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(false, null, $"{ex.GetType().Name}: {ex.Message}"); }
        finally { try { File.Delete(file); } catch { /* something it started still writes there; the next job has its own file */ } }
    }

    // On the command line, not in a script file: nothing on disk to swap between writing and running, and the program
    // allow-list lets the kid's PowerShell run no script files.
    private static string Encode(string script) => Convert.ToBase64String(Encoding.Unicode.GetBytes(
        "$ProgressPreference='SilentlyContinue';try{[Console]::OutputEncoding=New-Object Text.UTF8Encoding $false}catch{};\n" + script));

    /// <summary>Runs it with its output going to a file (not a pipe, which a program the script leaves running would hold
    /// open). Stops it, and whatever it started, at the time limit or when a parent switches access off.</summary>
    private async Task<(int? Code, string Note)> RunProcess(uint? session, string exe, string args, string file, TimeSpan limit, CancellationToken ct)
    {
        Sessions.Launched p;
        using (var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete | FileShare.Inheritable))
        using (var input = new FileStream("NUL", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Inheritable))
            p = Sessions.Launch(session, exe, args, input.SafeFileHandle, output.SafeFileHandle);
        using (p)
        {
            Own[p.Pid] = 0;
            try
            {
                var clock = Stopwatch.StartNew();
                while (p.ExitCode is null)
                {
                    var why = ct.IsCancellationRequested ? "the helper is stopping" : !SwitchedOn ? "stopped: troubleshooting access was switched off"
                        : clock.Elapsed > limit ? $"stopped after {limit.TotalSeconds:F0} seconds" : "";
                    if (why != "")
                    {
                        try { using var proc = Process.GetProcessById(p.Pid); proc.Kill(entireProcessTree: true); } catch (ArgumentException) { }
                        return (null, why);
                    }
                    await Task.Delay(200, CancellationToken.None);
                }
                return (p.ExitCode, "");
            }
            finally { Own.TryRemove(p.Pid, out _); }
        }
    }

    private static async Task<byte[]> ReadAsync(string file, CancellationToken ct)
    {
        using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[(int)Math.Min(f.Length, 32_000_000)];
        await f.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        return buffer;
    }

    /// <summary>Long output keeps its start and, more of, its end: that is where errors are.</summary>
    private static string Clip(string s) => s.Length <= MaxOutput ? s
        : $"{s[..(MaxOutput / 4)]}\n... ({s.Length - MaxOutput} characters left out) ...\n{s[^(MaxOutput * 3 / 4)..]}";
}
