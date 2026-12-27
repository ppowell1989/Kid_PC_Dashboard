using KidsPc.Helper;
using KidsPc.Shared;

// "KidsPcHelper.exe stress <kind> <seconds> <out.json>": one part of the hardware test, in its own process.
if (args.Length > 0 && args[0] == "stress") Environment.Exit(StressWorker.Run(args[1..]));

// "KidsPcHelper.exe screen": a picture of the screen it runs on, for troubleshooting access.
if (args.Length > 0 && args[0] == "screen") Environment.Exit(ScreenPicture.Run());

// Runs as a Windows service under LocalSystem (installed by setup\Install-KidPc.ps1).
// It is the only process holding admin rights and the hub's device token.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "KidsPcHelper");
builder.Logging.AddProvider(RingLog.Instance);   // last few hundred lines, for the "Check the PC" report
builder.Services.AddSingleton(DeviceConfig.Load());
builder.Services.AddSingleton(sp =>
{
    var cfg = sp.GetRequiredService<DeviceConfig>();
    var http = new HttpClient { BaseAddress = new Uri(cfg.HubUrl), Timeout = TimeSpan.FromSeconds(10) };
    http.DefaultRequestHeaders.Authorization = new("Bearer", cfg.DeviceToken);
    return http;
});
builder.Services.AddSingleton<StateCache>();
builder.Services.AddSingleton<GameLibrary>();
builder.Services.AddSingleton<Enforcer>();
builder.Services.AddSingleton<KidLockdown>();
builder.Services.AddSingleton<AppControl>();
builder.Services.AddSingleton<SteamLock>();
builder.Services.AddSingleton<SteamGifts>();
builder.Services.AddSingleton<SteamLicences>();
builder.Services.AddSingleton<GamePrograms>();
builder.Services.AddSingleton<AskForAdmin>();
builder.Services.AddSingleton<GameFirewall>();
builder.Services.AddSingleton<SteamRuntimes>();
builder.Services.AddSingleton<AdminRequests>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AdminRequests>());
builder.Services.AddSingleton<DefaultApps>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DefaultApps>());
builder.Services.AddSingleton<ChromePolicy>();
builder.Services.AddSingleton<AppInstaller>();
builder.Services.AddSingleton<GameDeployer>();
builder.Services.AddSingleton<EventQueue>();
builder.Services.AddSingleton<AddOns>();
builder.Services.AddSingleton<CommandRunner>();
builder.Services.AddSingleton<Diagnostics>();
builder.Services.AddSingleton<NetworkFilter>();
builder.Services.AddSingleton<TimeZoneSync>();
builder.Services.AddSingleton<Updater>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Updater>());
builder.Services.AddSingleton<PcHealth>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PcHealth>());
builder.Services.AddHostedService<PowerSettings>();
builder.Services.AddSingleton<HardwareTest>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<HardwareTest>());
builder.Services.AddSingleton<DriverUpdater>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DriverUpdater>());
builder.Services.AddHostedService<HubSync>();
builder.Services.AddHostedService<Troubleshooter>();
builder.Services.AddHostedService<ShellWatchdog>();
builder.Services.AddHostedService<ChromeHistory>();
builder.Services.AddHostedService<PipeServer>();
builder.Build().Run();
