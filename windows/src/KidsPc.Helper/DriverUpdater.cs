using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// Keeps the PC's drivers current by itself, so a fresh PC (or one after a big Windows update) doesn't sit on the
/// driver Windows happened to pick at setup:
///  - NVIDIA graphics: asks NVIDIA's own driver service for the newest WHQL Game Ready driver for this card and, when
///    it is newer than the installed one and has been out for <see cref="SettleDays"/> days (brand-new releases have
///    had crash reports of their own), downloads it, checks NVIDIA's signature and installs it silently.
///    A parent can pin a version from the hub (rules.drivers.nvidia_pin) to hold, or roll back to, a known-good one.
///  - Everything else (AMD chipset, network, audio): Windows Update's driver offers, installed through its own API.
/// Runs 3 minutes after start-up, then every 6 hours, or at once on the dashboard's update_drivers command. Never
/// while a game is running: a graphics driver install blanks the screen for a few seconds.
/// </summary>
public sealed class DriverUpdater(StateCache cache, EventQueue events, ILogger<DriverUpdater> log) : BackgroundService
{
    public const int SettleDays = 7;
    private static readonly string Dir = Path.Combine(DeviceConfig.Dir, "drivers");
    private readonly SemaphoreSlim _kick = new(0);
    private readonly object _gate = new();
    private readonly Dictionary<string, object?> _status = new() { ["state"] = "not checked yet" };

    // NVIDIA's product ids for its driver lookup (psid = series, pfid = card), from nvidia.com/Download/API/lookupValueSearch.aspx.
    private static readonly (string Name, int Psid, int Pfid)[] Cards =
    [
        ("RTX 5090 D v2", 131, 1092), ("RTX 5090 D", 131, 1067), ("RTX 5090", 131, 1066), ("RTX 5080", 131, 1065),
        ("RTX 5070 Ti", 131, 1068), ("RTX 5070", 131, 1070), ("RTX 5060 Ti", 131, 1076), ("RTX 5060", 131, 1078), ("RTX 5050", 131, 1090),
    ];

    public Dictionary<string, object?> Status { get { lock (_gate) return new(_status); } }

    private void Set(string key, object? value) { lock (_gate) _status[key] = value; }

    /// <summary>The dashboard's "update drivers now".</summary>
    public string CheckNow() { _kick.Release(); return "driver check started"; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await _kick.WaitAsync(TimeSpan.FromMinutes(3), ct);   // a timed wait: a WhenAny with WaitAsync left a waiter behind that swallowed the next "update now"
        while (!ct.IsCancellationRequested)
        {
            // Wait (up to the next round) for the kid to finish his game.
            var waited = 0;
            while ((PcHealth.GameRunning || HardwareTest.Running) && waited++ < 180) { Set("state", "waiting for the game to close"); await Task.Delay(TimeSpan.FromMinutes(2), ct); }
            Set("checked_at", DateTimeOffset.Now.ToString("o"));
            var rules = cache.Rules?.Drivers;
            if (rules is { Auto: false })
                Set("state", "automatic driver updates are off for this PC");
            else
            {
                Set("state", "checking");
                try { await NvidiaAsync(rules?.NvidiaPin ?? "", ct); }
                catch (Exception ex) { Set("nvidia_error", ex.Message); log.LogWarning("NVIDIA driver check: {Msg}", ex.Message); }
                try { await AmdChipsetAsync(ct); }
                catch (Exception ex) { Set("amd_chipset_error", ex.Message); log.LogWarning("AMD chipset check: {Msg}", ex.Message); }
                try { await Task.Run(WindowsUpdateDrivers, ct); }
                catch (Exception ex) { Set("windows_update_error", ex.Message); log.LogWarning("Windows Update driver check: {Msg}", ex.Message); }
                Set("state", "done");
            }
            await _kick.WaitAsync(TimeSpan.FromHours(6), ct);
        }
    }

    // --------------------------------------------------------------------------------------------- NVIDIA

    /// <summary>The NVIDIA card's name and its driver as NVIDIA numbers it (Windows' 32.0.15.7680 is NVIDIA's 576.80).</summary>
    public static (string Name, string Version)? InstalledNvidia()
    {
        foreach (var v in PcHealth.Wmi("SELECT Name, DriverVersion FROM Win32_VideoController"))
        {
            var name = v.GetValueOrDefault("Name") as string ?? "";
            if (!name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) continue;
            return (name, NvidiaVersion(v.GetValueOrDefault("DriverVersion") as string ?? ""));
        }
        return null;
    }

    public static string NvidiaVersion(string windowsVersion)
    {
        var parts = windowsVersion.Split('.');
        if (parts.Length < 4) return "";
        var digits = (parts[2] + parts[3].PadLeft(4, '0'));
        if (digits.Length < 5) return "";
        digits = digits[^5..];
        return $"{digits[..3]}.{digits[3..]}";
    }

    private static int Compare(string a, string b) =>
        decimal.TryParse(a, NumberStyles.Number, CultureInfo.InvariantCulture, out var x) && decimal.TryParse(b, NumberStyles.Number, CultureInfo.InvariantCulture, out var y)
            ? x.CompareTo(y) : 0;

    public sealed record NvidiaRelease(string Version, string Url, DateTime Released, string Name, string Size);

    /// <summary>NVIDIA's newest WHQL Game Ready (DCH, Windows 10/11 64-bit) drivers for a card, newest first.</summary>
    public static async Task<List<NvidiaRelease>> NvidiaReleasesAsync(HttpClient http, int psid, int pfid, int count, CancellationToken ct)
    {
        var url = "https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php" +
                  $"?func=DriverManualLookup&psid={psid}&pfid={pfid}&osID=57&languageCode=1033&beta=0&isWHQL=1&dltype=-1&dch=1&upCRD=0&qnf=0&sort1=0&numberOfResults={count}";
        using var doc = JsonDocument.Parse(await http.GetStringAsync(url, ct));
        var list = new List<NvidiaRelease>();
        if (!doc.RootElement.TryGetProperty("IDS", out var ids)) return list;
        foreach (var item in ids.EnumerateArray())
        {
            if (!item.TryGetProperty("downloadInfo", out var d)) continue;
            string S(string k) => d.TryGetProperty(k, out var v) ? Uri.UnescapeDataString(v.GetString() ?? "") : "";
            DateTime.TryParseExact(S("ReleaseDateTime"), "ddd MMM dd, yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var released);
            var dl = S("DownloadURL");
            if (!Uri.TryCreate(dl, UriKind.Absolute, out var u) || u.Scheme != "https" || !u.Host.EndsWith(".nvidia.com", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(new(S("Version"), dl, released, S("Name"), S("DownloadURLFileSize")));
        }
        return list.OrderByDescending(r => decimal.TryParse(r.Version, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : 0).ToList();
    }

    private async Task NvidiaAsync(string pin, CancellationToken ct)
    {
        var have = InstalledNvidia();
        if (have is null) { Set("nvidia", "no NVIDIA graphics card"); return; }
        var (name, installed) = have.Value;
        var card = Cards.FirstOrDefault(c => name.EndsWith(c.Name, StringComparison.OrdinalIgnoreCase) || name.Contains(c.Name + " ", StringComparison.OrdinalIgnoreCase));
        if (card.Pfid == 0) { Set("nvidia", new { card = name, installed, latest = "(card not in the lookup list)" }); return; }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var releases = await NvidiaReleasesAsync(http, card.Psid, card.Pfid, 10, ct);
        var newest = releases.FirstOrDefault();
        NvidiaRelease? target;
        string why;
        if (pin != "")
        {
            target = releases.FirstOrDefault(r => r.Version == pin);
            why = target is null ? $"pinned {pin}, but NVIDIA's list of recent drivers doesn't have it" : $"pinned by a parent to {pin}";
            if (target is not null && Compare(target.Version, installed) == 0) target = null;
        }
        else
        {
            target = releases.FirstOrDefault(r => r.Released != default && DateTime.Today - r.Released.Date >= TimeSpan.FromDays(SettleDays));
            why = newest is not null && newest != target ? $"newest is {newest.Version} ({newest.Released:MMM d}); waiting {SettleDays} days after a release before installing it" : "newest";
            if (target is not null && Compare(target.Version, installed) <= 0) target = null;
        }
        Set("nvidia", new { card = name, installed, newest = newest?.Version, newest_released = newest?.Released.ToString("yyyy-MM-dd"), pin, plan = target?.Version ?? "keep installed", why });
        if (target is null) return;
        if (PcHealth.GameRunning || HardwareTest.Running) { Set("state", "NVIDIA driver waits for the game to close"); return; }
        await InstallNvidiaAsync(target, installed, ct);
    }

    private async Task InstallNvidiaAsync(NvidiaRelease r, string installed, CancellationToken ct)
    {
        Directory.CreateDirectory(Dir);
        var file = Path.Combine(Dir, $"nvidia-{r.Version}.exe");
        Set("state", $"downloading NVIDIA {r.Version} ({r.Size})");
        log.LogInformation("downloading NVIDIA driver {Version} from {Url}", r.Version, r.Url);
        if (!File.Exists(file))
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromHours(2) };
            using var resp = await http.GetAsync(r.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            var part = file + ".part";
            await using (var fs = File.Create(part))
                await resp.Content.CopyToAsync(fs, ct);
            if (resp.Content.Headers.ContentLength is { } len && new FileInfo(part).Length != len)
                throw new IOException("download was cut short");
            File.Move(part, file, overwrite: true);
        }
        // NVIDIA signs its installers; a file that isn't signed by NVIDIA is deleted, not run.
        var (_, sig) = PcHealth.Run("powershell.exe",
            $"-NoProfile -NonInteractive -Command \"$s = Get-AuthenticodeSignature -LiteralPath '{file}'; \\\"$($s.Status)|$($s.SignerCertificate.Subject)\\\"\"", 60_000);
        if (!sig.StartsWith("Valid|", StringComparison.Ordinal) || !sig.Contains("NVIDIA Corporation", StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(file);
            throw new InvalidOperationException($"NVIDIA download failed its signature check ({sig.Trim()})");
        }
        if (PcHealth.GameRunning || HardwareTest.Running) { Set("state", "NVIDIA driver downloaded; waits for the game to close"); return; }

        cache.AddMessage(new ParentMessage(-Random.Shared.Next(1, int.MaxValue), "Your PC",
            "Updating the graphics driver. The screen may go black for a few seconds. Don't turn the PC off.", DateTimeOffset.Now));
        await Task.Delay(TimeSpan.FromSeconds(20), ct);
        Set("state", $"installing NVIDIA {r.Version}");
        log.LogInformation("installing NVIDIA driver {Version} (was {Was})", r.Version, installed);
        // -s: silent, -noreboot: we restart on our terms (Windows Update guard tells the parents). The installer
        // passes these on from its self-extractor to setup.exe.
        var (code, output) = await Task.Run(() => PcHealth.Run(file, "-s -noreboot", (int)TimeSpan.FromMinutes(25).TotalMilliseconds), ct);
        var now = InstalledNvidia()?.Version ?? "";
        Set("nvidia_install", new { version = r.Version, exit_code = code, now_installed = now, at = DateTimeOffset.Now.ToString("o"), output = output.Length > 400 ? output[..400] : output });
        if (now == r.Version)
        {
            events.Add("driver_updated", $"Graphics driver updated: NVIDIA {installed} → {r.Version}");
            log.LogInformation("NVIDIA driver now {Version}", now);
            try { File.Delete(file); } catch { }
        }
        else
        {
            events.Add("driver_update_failed", $"Couldn't update the NVIDIA graphics driver to {r.Version} (installer exit {code}); still on {now}");
            log.LogWarning("NVIDIA install exit {Code}, now {Now}", code, now);
        }
    }

    // --------------------------------------------------------------------------------------------- AMD chipset

    /// <summary>The installed "AMD Chipset Software" package version, or "" when only Windows Update's drivers are on.</summary>
    public static string InstalledAmdChipset()
    {
        foreach (var root in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(root);
            if (k is null) continue;
            foreach (var name in k.GetSubKeyNames())
            {
                using var s = k.OpenSubKey(name);
                if (s?.GetValue("DisplayName") is string dn && dn.StartsWith("AMD Chipset Software", StringComparison.OrdinalIgnoreCase))
                    return s.GetValue("DisplayVersion") as string ?? "?";
            }
        }
        return "";
    }

    /// <summary>The motherboard's AMD chipset (A620, B650, X870...) for AMD's download page, from the board's product name.</summary>
    public static string? AmdChipsetPage()
    {
        var cpu = PcHealth.Wmi("SELECT Name FROM Win32_Processor").FirstOrDefault()?.GetValueOrDefault("Name") as string ?? "";
        if (!cpu.Contains("AMD", StringComparison.OrdinalIgnoreCase)) return null;
        var board = PcHealth.Wmi("SELECT Product FROM Win32_BaseBoard").FirstOrDefault()?.GetValueOrDefault("Product") as string ?? "";
        var m = System.Text.RegularExpressions.Regex.Match(board, @"\b([ABX](?:620|650|670|840|850|870))(?!\d)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var chip = m.Success ? m.Groups[1].Value.ToLowerInvariant() : "b650";   // every AM5 chipset gets the same package
        return $"https://www.amd.com/en/support/downloads/drivers.html/chipsets/am5/{chip}.html";
    }

    private static readonly System.Text.RegularExpressions.Regex AmdChipsetLink =
        new(@"https://drivers\.amd\.com/drivers/amd_chipset_software_(\d+(?:\.\d+){2,3})\.exe", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// AMD's chipset package (PSP, SMBus, GPIO, power plan and CPU scheduling drivers). Windows Update only carries old
    /// pieces of it, so the newest is read off AMD's download page for this board's chipset and installed silently
    /// (/S) when it is newer than the installed package. drivers.amd.com refuses downloads without amd.com as referrer.
    /// </summary>
    private async Task AmdChipsetAsync(CancellationToken ct)
    {
        var page = AmdChipsetPage();
        if (page is null) { Set("amd_chipset", "not an AMD PC"); return; }
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Safari/537.36");
        var html = await http.GetStringAsync(page, ct);
        var m = AmdChipsetLink.Match(html);
        var installed = InstalledAmdChipset();
        if (!m.Success) { Set("amd_chipset", new { installed, page, newest = "(no download link on AMD's page)" }); return; }
        var newest = m.Groups[1].Value;
        var newer = installed == "" || (Version.TryParse(newest, out var n) && Version.TryParse(installed, out var i) && n > i);
        Set("amd_chipset", new { installed = installed == "" ? "(package not installed; Windows Update drivers only)" : installed, newest, page, plan = newer ? newest : "keep installed" });
        if (!newer) return;
        if (PcHealth.GameRunning || HardwareTest.Running) { Set("state", "AMD chipset update waits for the game to close"); return; }

        Directory.CreateDirectory(Dir);
        var file = Path.Combine(Dir, $"amd_chipset_software_{newest}.exe");
        if (!File.Exists(file))
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, m.Value);
            req.Headers.Referrer = new Uri(page);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            var part = file + ".part";
            await using (var fs = File.Create(part)) await resp.Content.CopyToAsync(fs, ct);
            File.Move(part, file, overwrite: true);
        }
        var (_, sig) = PcHealth.Run("powershell.exe",
            $"-NoProfile -NonInteractive -Command \"$s = Get-AuthenticodeSignature -LiteralPath '{file}'; \\\"$($s.Status)|$($s.SignerCertificate.Subject)\\\"\"", 60_000);
        if (!sig.StartsWith("Valid|", StringComparison.Ordinal) || !sig.Contains("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(file);
            throw new InvalidOperationException($"AMD download failed its signature check ({sig.Trim()})");
        }
        Set("state", $"installing AMD chipset {newest}");
        log.LogInformation("installing AMD chipset software {Version} (was {Was})", newest, installed);
        var (code, output) = await Task.Run(() => PcHealth.Run(file, "/S", (int)TimeSpan.FromMinutes(20).TotalMilliseconds), ct);
        var now = InstalledAmdChipset();
        // Seen on both kid PCs: over an older package, the first run only removes it (exit 2, nothing installed) and a
        // second run puts the new one on (exit 2 again, which here just means "restart to finish").
        if (now == "" && installed != "")
        {
            log.LogInformation("AMD chipset: first run removed {Was}; running the installer again", installed);
            (code, output) = await Task.Run(() => PcHealth.Run(file, "/S", (int)TimeSpan.FromMinutes(20).TotalMilliseconds), ct);
            now = InstalledAmdChipset();
        }
        Set("amd_chipset_install", new { version = newest, exit_code = code, now_installed = now, at = DateTimeOffset.Now.ToString("o"), output = output.Length > 300 ? output[..300] : output });
        if (now == newest || (code is 0 or 2 && now != "" && now != installed))
        {
            events.Add("driver_updated", $"AMD chipset drivers updated to {newest}{(installed == "" ? "" : $" (was {installed})")}. A restart finishes it.");
            try { File.Delete(file); } catch { }
        }
        else events.Add("driver_update_failed", $"Couldn't update the AMD chipset drivers to {newest} (installer exit {code})");
    }

    // --------------------------------------------------------------------------------------------- Windows Update

    /// <summary>Windows Update's driver offers (chipset, network, audio...), installed through its own API.
    /// NVIDIA display drivers are left to the NVIDIA path above, which tracks NVIDIA's releases (and a parent's pin).</summary>
    private void WindowsUpdateDrivers()
    {
        var type = Type.GetTypeFromProgID("Microsoft.Update.Session") ?? throw new InvalidOperationException("Windows Update API missing");
        dynamic session = Activator.CreateInstance(type)!;
        session.ClientApplicationID = "KidsPc helper";
        dynamic searcher = session.CreateUpdateSearcher();
        dynamic result = searcher.Search("IsInstalled=0 and Type='Driver' and IsHidden=0");
        var offered = new List<string>();
        dynamic toInstall = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.UpdateColl")!)!;
        var nvidiaHandled = InstalledNvidia() is not null;
        dynamic updates = result.Updates;
        for (var i = 0; i < (int)updates.Count; i++)
        {
            dynamic u = updates.Item(i);
            string title = u.Title;
            offered.Add(title);
            if (nvidiaHandled && title.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) && title.Contains("Display", StringComparison.OrdinalIgnoreCase)) continue;
            if (!(bool)u.EulaAccepted) u.AcceptEula();
            toInstall.Add(u);
        }
        Set("windows_update_offered", offered);
        if ((int)toInstall.Count == 0) { Set("windows_update", "no driver updates offered"); return; }
        if (PcHealth.GameRunning || HardwareTest.Running) { Set("windows_update", "driver updates wait for the game to close"); return; }

        dynamic downloader = session.CreateUpdateDownloader();
        downloader.Updates = toInstall;
        downloader.Download();
        dynamic installer = session.CreateUpdateInstaller();
        installer.Updates = toInstall;
        dynamic res = installer.Install();
        var done = new List<string>();
        var failed = new List<string>();
        for (var i = 0; i < (int)toInstall.Count; i++)
        {
            string title = toInstall.Item(i).Title;
            int code = res.GetUpdateResult(i).ResultCode;   // 2 = succeeded, 3 = succeeded with errors
            (code is 2 or 3 ? done : failed).Add(title);
        }
        bool reboot = res.RebootRequired;
        Set("windows_update", new { installed = done, failed, reboot_needed = reboot, at = DateTimeOffset.Now.ToString("o") });
        if (done.Count > 0) events.Add("driver_updated", $"Drivers updated by Windows Update: {string.Join("; ", done)}{(reboot ? ". A restart finishes it." : "")}");
        if (failed.Count > 0) events.Add("driver_update_failed", $"Windows Update couldn't install: {string.Join("; ", failed)}");
        log.LogInformation("Windows Update drivers: {Done} installed, {Failed} failed, restart {Reboot}", done.Count, failed.Count, reboot);
    }
}
