using System.Text;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// Puts the Xbox app on the PC as SYSTEM, like the other stores: winget's Store source first (it's an ordinary Store app,
/// not an Xbox games package), then the Store's own install service for every account. If neither does, its Store page
/// opens on the kid's screen when a parent presses Sign in, where one press of Install puts it on.
/// </summary>
public static class XboxAppSetup
{
    public static string LastTranscript { get; private set; } = "";

    /// <summary>"" when the Xbox app is on the PC afterwards, otherwise a short plain reason.</summary>
    public static async Task<string> InstallAsync(ILogger log, CancellationToken ct = default)
    {
        var t = new StringBuilder();
        void Note(string s) { t.AppendLine($"{DateTimeOffset.Now:HH:mm:ss} {s}"); log.LogInformation("xbox app: {Msg}", s); }
        try
        {
            var winget = Minecraft.WingetExe();
            if (winget != "")
            {
                var (code, output) = await GamingServicesSetup.RunAsync(winget,
                    $"install --id {XboxApp.ProductId} --source msstore --accept-package-agreements --accept-source-agreements --silent --disable-interactivity",
                    TimeSpan.FromMinutes(20), ct);
                Note($"winget install exited {GamingServicesSetup.Hex(code)}: {GamingServicesSetup.Last(output)}");
                if (await AppearedAsync(ct)) return "";
            }
            var (c2, o2) = await GamingServicesSetup.StoreInstallAsync(XboxApp.ProductId, ct);
            Note($"Store install service exited {c2}: {GamingServicesSetup.Last(o2, 800)}");
            if (await AppearedAsync(ct)) return "";
            var said = GamingServicesSetup.StoreResult(o2);
            return $"The Microsoft Store didn't put the Xbox app on by itself ({(said == "" ? "no answer" : said)}). "
                + "Press Sign in for the Xbox app on the PCs page: its Store page opens on the kid's screen, and pressing Install there once puts it on.";
        }
        catch (Exception ex)
        {
            Note($"failed: {ex.Message}");
            return ex.Message;
        }
        finally { LastTranscript = t.ToString(); }
    }

    private static async Task<bool> AppearedAsync(CancellationToken ct)
    {
        for (var i = 0; i < 20; i++)
        {
            if (XboxApp.OnPc()) return true;
            await Task.Delay(3000, ct);
        }
        return false;
    }

    public static object Report(string kidSid) => new
    {
        on_pc = XboxApp.OnPc(),
        app_id_for_kid = kidSid == "" ? null : XboxApp.AppIdFor(kidSid),
        last_install = LastTranscript.Split('\n').Select(l => l.TrimEnd()).Where(l => l != "").ToArray(),
    };
}
