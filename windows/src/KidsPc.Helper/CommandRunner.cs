using System.Diagnostics;
using System.Net.Http.Json;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>Carries out one-off commands from the dashboard and reports the result back.</summary>
public sealed class CommandRunner(HttpClient http, DeviceConfig cfg, StateCache cache, AppInstaller apps, AdminRequests admin, Updater updater, GameDeployer deployer, Diagnostics diagnostics, DriverUpdater drivers, HardwareTest hwtest, AddOns addons, ILogger<CommandRunner> log)
{
    private readonly Dictionary<int, (bool Ok, string Result)> _done = [];   // ran, but the hub may not know yet

    public async Task RunAsync(List<HubCommand> commands, CancellationToken ct)
    {
        foreach (var c in commands)
        {
            if (!_done.TryGetValue(c.Id, out var outcome))
            {
                outcome = c.Kind == "diagnose" ? await Diagnose(ct) : Execute(c);
                _done[c.Id] = outcome;
                log.LogInformation("command {Id} {Kind}: {Result}", c.Id, c.Kind, outcome.Result);
            }
            var r = await http.PostAsJsonAsync($"/api/device/commands/{c.Id}", new { ok = outcome.Ok, result = outcome.Result }, ct);
            if (r.IsSuccessStatusCode) _done.Remove(c.Id);
        }
    }

    private async Task<(bool, string)> Diagnose(CancellationToken ct)
    {
        try { return await diagnostics.SendAsync(ct); }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private (bool, string) Execute(HubCommand c)
    {
        try
        {
            switch (c.Kind)
            {
                case "message":
                    cache.AddMessage(new ParentMessage(c.Id, c.CreatedBy, c.Arg, DateTimeOffset.Now));
                    return (true, "shown");
                case "restart":
                case "shutdown":
                    var flag = c.Kind == "restart" ? "/r" : "/s";
                    Process.Start(new ProcessStartInfo("shutdown.exe", $"{flag} /t 60 /c \"{c.CreatedBy} is {(c.Kind == "restart" ? "restarting" : "shutting down")} this PC in 1 minute.\"")
                        { UseShellExecute = false, CreateNoWindow = true });
                    cache.AddMessage(new ParentMessage(c.Id, c.CreatedBy, $"This PC will {(c.Kind == "restart" ? "restart" : "shut down")} in 1 minute. Save your game!", DateTimeOffset.Now));
                    return (true, "in 60 seconds");
                case "open_signin":   // a parent's Sign in button: the store opens on the kid's screen for its sign-in
                    return deployer.OpenSignIn(c.Arg, Sessions.KidIsAtConsole(cfg.KidUser));
                case "run_admin":     // a parent said yes to a program that asked for an administrator: arg = the request's number
                    return admin.Run(int.TryParse(c.Arg, out var ask) ? ask : 0);
                case "desktop":       // a parent's "Windows desktop for a while": arg = minutes (default 30), or "off"
                    if (c.Arg == "off") return (true, DesktopMode.Stop() ? "the kid screen comes back: he's signed out now" : "it wasn't on");
                    var minutes = int.TryParse(c.Arg, out var m) && m is > 0 and <= 120 ? m : 30;
                    DesktopMode.Start(TimeSpan.FromMinutes(minutes));
                    return (true, $"he's signed out now; his next sign-in gets the Windows desktop for {minutes} minutes");
                case "curseforge":    // a parent's "Open CurseForge", for WoW add-ons: arg = minutes (default 30), or "off"
                    if (c.Arg == "off") return (true, addons.Stop() ? "CurseForge closes now" : "it wasn't open");
                    return addons.Start(TimeSpan.FromMinutes(int.TryParse(c.Arg, out var cf) && cf is > 0 and <= 120 ? cf : 30), Sessions.KidIsAtConsole(cfg.KidUser));
                case "install_app" when c.Arg == "kidspc":      // the shell and helper themselves: "Install now" on the dashboard
                    return (true, updater.InstallNow(c.CreatedBy));
                case "hwtest":         // the overnight hardware test: arg quick / full / long
                    return (true, hwtest.Start(c.Arg, c.CreatedBy));
                case "hwtest_stop":
                    return (true, hwtest.Stop(c.CreatedBy));
                case "update_drivers":   // "Update drivers now": NVIDIA and Windows Update drivers, once no game is running
                    return (true, drivers.CheckNow());
                case "install_app":
                    apps.InstallNow(c.Arg);
                    return (true, "install started");
                default:
                    return (false, $"unknown command {c.Kind}");
            }
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}
