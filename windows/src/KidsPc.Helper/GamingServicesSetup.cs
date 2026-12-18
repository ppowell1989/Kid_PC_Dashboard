using System.Text;
using KidsPc.Shared;

namespace KidsPc.Helper;

/// <summary>
/// Puts Xbox Gaming Services (what Minecraft for Windows, Bedrock, needs) on the PC as SYSTEM, without anyone at the PC,
/// trying one way after another until it is there:
///
/// 1. winget's Store source (worked on CI, a clean PC).
/// 2. winget repair. Adam's real PC (2026-12-18) answered step 1 with 0x8A15002B, "no applicable update": winget
///    believed Gaming Services was already there (a leftover from the PC maker's setup, GUESS), so it only looked for an
///    update, found none and stopped, while nothing worked. Repair makes the Store put the whole package back.
/// 3. If the files are there but Windows hasn't set the package up for anyone ("staged", no service: Adam's PC after
///    the repair), set it up for every account, which Windows finishes at the next sign-in at the latest.
/// 4. The Microsoft Store's own install service, asked directly for every account on the PC (what winget does
///    underneath, without winget deciding first whether it is already installed).
///
/// Each step's output is kept (LastTranscript) for "Check the PC", so a failure says why.
/// </summary>
public static class GamingServicesSetup
{
    /// <summary>winget: "No applicable update found", meaning it thinks the package is installed already.</summary>
    public const int WingetUpdateNotApplicable = unchecked((int)0x8A15002B);

    private const string WingetArgs = "--accept-package-agreements --accept-source-agreements --silent --disable-interactivity";

    public static string LastTranscript { get; private set; } = "";

    /// <summary>Returns "" when Gaming Services is on the PC afterwards, otherwise a short plain reason.</summary>
    public static async Task<string> InstallAsync(ILogger log, CancellationToken ct = default)
    {
        // Both the Gaming Services app and the Minecraft Launcher (which needs it) may ask at once: one run at a time.
        await Gate.WaitAsync(ct);
        try
        {
            if (Minecraft.GamingServicesReady()) return "";
            return await InstallOnceAsync(log, ct);
        }
        finally { Gate.Release(); }
    }

    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static async Task<string> InstallOnceAsync(ILogger log, CancellationToken ct)
    {
        var t = new StringBuilder();
        void Note(string s) { t.AppendLine($"{DateTimeOffset.Now:HH:mm:ss} {s}"); log.LogInformation("gamingservices: {Msg}", s); }
        string reason = "";
        try
        {
            var winget = Minecraft.WingetExe();
            if (winget != "")
            {
                var (code, output) = await RunAsync(winget, $"install --id {Minecraft.GamingServicesStoreId} --source msstore {WingetArgs}", TimeSpan.FromMinutes(20), ct);
                Note($"winget install exited {Hex(code)}: {Last(output)}");
                if (await AppearedAsync(ct)) return "";
                reason = code == WingetUpdateNotApplicable
                    ? "Windows thought Gaming Services was already there, but it isn't."
                    : $"winget's Store install ended with {Hex(code)}.";

                (code, output) = await RunAsync(winget, $"repair --id {Minecraft.GamingServicesStoreId} --source msstore {WingetArgs}", TimeSpan.FromMinutes(20), ct);
                Note($"winget repair exited {Hex(code)}: {Last(output)}");
                if (await AppearedAsync(ct)) return "";
            }
            else
            {
                Note("winget (App Installer) isn't on this PC");
                reason = "Windows' App Installer (winget) isn't on this PC.";
            }

            // The files may be on the PC while Windows hasn't set Gaming Services up for anyone ("staged"), so it has no
            // service. Setting it up for every account makes Windows finish it, at the latest when the kid next signs in.
            if (Minecraft.GamingServicesExe() != "")
            {
                var (pc, po) = await PowerShellAsync(ProvisionScript, TimeSpan.FromMinutes(10), ct);
                Note($"set up for every account exited {pc}: {Last(po)}");
                if (await AppearedAsync(ct)) return "";
            }

            var (psCode, psOut) = await StoreInstallAsync(Minecraft.GamingServicesStoreId, ct);
            Note($"Store install service exited {psCode}: {Last(psOut, 1200)}");
            if (await AppearedAsync(ct)) return "";
            if (Minecraft.GamingServicesExe() != "" && Provisioned())
                return AppInstaller.FinishesAtSignIn + "Xbox Gaming Services is on the PC. Windows switches it on the next time the kid signs in "
                    + "(or the PC restarts), and Minecraft for Windows goes on after that by itself.";
            var storeSaid = psOut.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("RESULT ")) ?? "";
            return $"{reason} The Microsoft Store's own installer didn't finish it either ({(storeSaid == "" ? $"exit {psCode}" : storeSaid[7..])}).";
        }
        catch (Exception ex)
        {
            Note($"failed: {ex.Message}");
            return reason == "" ? ex.Message : $"{reason} {ex.Message}";
        }
        finally
        {
            LastTranscript = t.ToString();
        }
    }

    /// <summary>The Store writes the last files (and starts the services) a little after it says it is done.</summary>
    private static async Task<bool> AppearedAsync(CancellationToken ct)
    {
        for (var i = 0; i < 20; i++)
        {
            if (Minecraft.GamingServicesReady()) return true;
            await Task.Delay(3000, ct);
        }
        return false;
    }

    private static bool Provisioned()
    {
        var (_, o) = PcHealth.Run("powershell.exe", "-NoProfile -NonInteractive -Command \"@(Get-AppxProvisionedPackage -Online | Where-Object DisplayName -eq 'Microsoft.GamingServices').Count\"", 60_000);
        return int.TryParse(o.Trim(), out var n) && n > 0;
    }

    /// <summary>The Store's own install service, for every account on the PC, for one Store product. Ends with a
    /// "RESULT ..." line.</summary>
    public static Task<(int Code, string Output)> StoreInstallAsync(string productId, CancellationToken ct) =>
        PowerShellAsync(StoreScript.Replace("__PRODUCT__", productId), TimeSpan.FromMinutes(25), ct);

    public static string StoreResult(string output) =>
        output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("RESULT "))?[7..] ?? "";

    internal static Task<(int Code, string Output)> PowerShellAsync(string script, TimeSpan timeout, CancellationToken ct) =>
        RunAsync("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}", timeout, ct);

    /// <summary>Sets the Gaming Services package that is on the PC up for every account (what winget does after a
    /// whole-PC Store install), then starts its services if Windows made them.</summary>
    private const string ProvisionScript = """
        $ErrorActionPreference = 'Stop'
        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperationWithProgress`2' } | Select-Object -First 1
        [void][Windows.Management.Deployment.PackageManager, Windows.Management.Deployment, ContentType = WindowsRuntime]
        try {
          $pm = New-Object Windows.Management.Deployment.PackageManager
          $op = $pm.ProvisionPackageForAllUsersAsync('Microsoft.GamingServices_8wekyb3d8bbwe')
          $t = $asTask.MakeGenericMethod([Windows.Management.Deployment.DeploymentResult], [Windows.Management.Deployment.DeploymentProgress]).Invoke($null, @($op))
          [void]$t.Wait(-1)
          $r = $t.Result
          "provisioned: error=$($r.ErrorText) $($r.ExtendedErrorCode)"
        } catch { "provision failed: $($_.Exception.Message)" }
        Get-AppxProvisionedPackage -Online | Where-Object DisplayName -eq 'Microsoft.GamingServices' | ForEach-Object { "provisioned package $($_.PackageName)" }
        Get-Service GamingServices, GamingServicesNet -ErrorAction SilentlyContinue | ForEach-Object { try { Start-Service $_.Name } catch { }; "service $($_.Name) $((Get-Service $_.Name).Status)" }
        """;

    /// <summary>What Windows says about Gaming Services right now, for "Check the PC": the package for every account,
    /// whether it is set up for new accounts, its services, and what winget thinks is installed.</summary>
    public static object Report()
    {
        var (_, ps) = PcHealth.Run("powershell.exe", "-NoProfile -NonInteractive -Command \""
            + "Get-AppxPackage -AllUsers -Name Microsoft.GamingServices | ForEach-Object { 'package ' + $_.PackageFullName + ' status=' + $_.Status + ' at ' + $_.InstallLocation + ' users=' + (($_.PackageUserInformation | ForEach-Object { $_.UserSecurityId.Username + ':' + $_.InstallState }) -join ',') }; "
            + "Get-AppxProvisionedPackage -Online | Where-Object DisplayName -like '*GamingServices*' | ForEach-Object { 'provisioned ' + $_.PackageName }; "
            + "Get-Service GamingServices, GamingServicesNet -ErrorAction SilentlyContinue | ForEach-Object { 'service ' + $_.Name + ' ' + $_.Status + ' ' + $_.StartType }\"", 60_000);
        var winget = Minecraft.WingetExe();
        var listed = winget == "" ? "" : PcHealth.Run(winget, $"list --id {Minecraft.GamingServicesStoreId} --accept-source-agreements --disable-interactivity", 60_000).Output;
        return new
        {
            exe = Minecraft.GamingServicesExe(),
            ready = Minecraft.GamingServicesReady(),
            windows_says = ps.Split('\n').Select(l => l.Trim()).Where(l => l != "").ToArray(),
            winget_list = Last(listed, 800),
            last_install = LastTranscript.Split('\n').Select(l => l.TrimEnd()).Where(l => l != "").ToArray(),
        };
    }

    /// <summary>Asks the Store's install service (AppInstallManager) for Gaming Services for every account on the PC and
    /// waits for it, printing the state as it goes and "RESULT ..." at the end. Windows PowerShell 5.1 can reach the Store's
    /// Windows Runtime API, which .NET 8 can't without an extra SDK.</summary>
    private const string StoreScript = """
        $ErrorActionPreference = 'Stop'
        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1
        function Await($op, [Type]$type) { $t = $asTask.MakeGenericMethod($type).Invoke($null, @($op)); [void]$t.Wait(-1); $t.Result }
        [void][Windows.ApplicationModel.Store.Preview.InstallControl.AppInstallManager, Windows.ApplicationModel.Store.Preview, ContentType = WindowsRuntime]
        [void][Windows.ApplicationModel.Store.Preview.InstallControl.AppInstallOptions, Windows.ApplicationModel.Store.Preview, ContentType = WindowsRuntime]
        $listType = [System.Collections.Generic.IReadOnlyList[Windows.ApplicationModel.Store.Preview.InstallControl.AppInstallItem]]
        function Try-Install([bool]$repair) {
          $m = New-Object Windows.ApplicationModel.Store.Preview.InstallControl.AppInstallManager
          $o = New-Object Windows.ApplicationModel.Store.Preview.InstallControl.AppInstallOptions
          $o.InstallForAllUsers = $true
          $o.AllowForcedAppRestart = $true
          $o.Repair = $repair
          $o.InstallInProgressToastNotificationMode = 'NoToast'
          $o.CompletedInstallToastNotificationMode = 'NoToast'
          $items = Await ($m.StartProductInstallAsync('__PRODUCT__', '', 'KidsPc', '', $o)) $listType
          if (-not $items -or $items.Count -eq 0) { return 'the Store had nothing to install' }
          $until = (Get-Date).AddMinutes(20); $last = ''
          while ((Get-Date) -lt $until) {
            $states = @($items | ForEach-Object { $s = $_.GetCurrentStatus(); $hr = if ($s.ErrorCode) { '0x{0:X8}' -f $s.ErrorCode.HResult } else { 'ok' }; "$($_.PackageFamilyName) $($s.InstallState) $([int]$s.PercentComplete)% $hr" })
            $now = $states -join '; '
            if ($now -ne $last) { [Console]::Out.WriteLine("repair=$repair $now"); $last = $now }
            if (@($items | Where-Object { "$($_.GetCurrentStatus().InstallState)" -in 'Error', 'Canceled' }).Count) { return "Store error: $last" }
            if (@($items | Where-Object { "$($_.GetCurrentStatus().InstallState)" -ne 'Completed' }).Count -eq 0) { return 'done' }
            Start-Sleep -Seconds 3
          }
          return "still not finished after 20 minutes: $last"
        }
        $said = ''
        foreach ($repair in $false, $true) {
          try { $said = Try-Install $repair } catch { $said = $_.Exception.Message; [Console]::Out.WriteLine("repair=$repair failed: $said") }
          if ($said -eq 'done') { 'RESULT done'; exit 0 }
        }
        "RESULT $said"; exit 2
        """;

    internal static string Hex(int code) => code is >= 0 and < 0x10000 ? code.ToString() : $"0x{code:X8}";

    internal static string Last(string output, int max = 400)
    {
        // winget draws progress bars with \r and block characters; keep only the readable lines.
        var lines = output.Replace("\r", "\n").Split('\n').Select(l => l.Trim())
            .Where(l => l.Length > 1 && l.Any(char.IsLetter) && !l.Contains('█') && !l.Contains('▒')).ToArray();
        var s = string.Join(" | ", lines);
        return s.Length <= max ? s : "..." + s[^max..];
    }

    internal static async Task<(int Code, string Output)> RunAsync(string exe, string args, TimeSpan timeout, CancellationToken ct)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        })!;
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        try { await p.WaitForExitAsync(ct).WaitAsync(timeout, ct); }
        catch (TimeoutException) { try { p.Kill(true); } catch { } return (-1, "timed out"); }
        return (p.ExitCode, await outTask + await errTask);
    }
}
