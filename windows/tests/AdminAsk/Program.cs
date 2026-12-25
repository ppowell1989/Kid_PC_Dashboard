// The administrator-request part of the helper on its own, for AdminAsk.ps1. Runs as SYSTEM like the real service, but
// takes whoever is at the CI machine's screen for "the kid", without the lockdown that would close CI's own programs.
//   AdminAsk.exe <hub> <device token> <screen's user> <folder>: until <folder>\stop exists
//   AdminAsk.exe start <standard user> <program> <options>: ElevatedStart by itself, for an account that isn't an administrator
using System.Net.Http.Json;
using KidsPc.Helper;
using KidsPc.Shared;
using Microsoft.Extensions.Logging;

using var logs = LoggerFactory.Create(b => b.AddConsole());
if (args[0] == "start")
{
    Console.WriteLine(ElevatedStart.Start(Sessions.ConsoleSessionId, args[1], args[2], args[3], null));
    return;
}
var cfg = new DeviceConfig { HubUrl = args[0], DeviceToken = args[1], KidUser = args[2] };
var http = new HttpClient { BaseAddress = new Uri(cfg.HubUrl), Timeout = TimeSpan.FromSeconds(10) };
http.DefaultRequestHeaders.Authorization = new("Bearer", cfg.DeviceToken);
var events = new EventQueue();
var admin = new AdminRequests(http, cfg, new StateCache(), events, logs.CreateLogger<AdminRequests>(),
    new GameLibrary(cfg, logs.CreateLogger<GameLibrary>()));
await admin.StartAsync(default);
File.WriteAllText(Path.Combine(args[3], "ready"), "");
while (!File.Exists(Path.Combine(args[3], "stop")))
{
    var rules = await http.GetFromJsonAsync<Rules>("/api/device/rules", Json.Options);
    foreach (var c in rules!.Commands ?? [])
    {
        var (ok, result) = c.Kind == "run_admin" ? admin.Run(int.Parse(c.Arg)) : (true, "not part of this test");
        Console.WriteLine($"command {c.Kind} {c.Arg}: {ok} {result}");
        await http.PostAsJsonAsync($"/api/device/commands/{c.Id}", new { ok, result });
    }
    await events.FlushAsync(http, default);
    await Task.Delay(1000);
}
Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(admin.Report()));
await admin.StopAsync(default);
