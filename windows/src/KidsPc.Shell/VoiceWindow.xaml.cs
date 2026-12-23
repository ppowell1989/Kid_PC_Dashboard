using System.IO;
using System.Windows;
using KidsPc.Shared;
using Microsoft.Web.WebView2.Core;

namespace KidsPc.Shell;

/// <summary>
/// The kid's side of voice chat: a WebView2 page served from the app's own Assets folder under a
/// virtual https host, so the browser engine treats it as a secure origin and allows the microphone.
/// A normal program window, not a pop-up above everything: a game in front covers it (he keeps talking), and the
/// bar along the bottom has a "Voice chat" button to bring it back or put it down, like any other program.
/// </summary>
public partial class VoiceWindow : Window
{
    private const string Host = "kidspc.local";

    private bool _pageReady;
    private readonly List<string> _toSay = [];   // for the page, once it has loaded

    /// <param name="calling">Who is being rung ("" when nobody is).</param>
    /// <param name="behind">Open under everything, without taking the keyboard: he answered from inside a game.</param>
    public VoiceWindow(VoiceToken vt, string kidName, string theme, bool family = false, string calling = "", bool behind = false)
    {
        InitializeComponent();
        if (behind)
        {
            ShowActivated = false;
            SourceInitialized += (_, _) => SetWindowPos(new System.Windows.Interop.WindowInteropHelper(this).Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        if (family) Title = VoiceTitle.Text = "Family voice";   // the brothers' room: no invite links, just family
        Loaded += async (_, _) =>
        {
          try
          {
            var userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KidsPc", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            await Web.EnsureCoreWebView2Async(env);
            var core = Web.CoreWebView2;
            core.SetVirtualHostNameToFolderMapping(Host, Path.Combine(AppContext.BaseDirectory, "Assets"), CoreWebView2HostResourceAccessKind.DenyCors);
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.PermissionRequested += (_, e) =>
            {
                var ours = e.Uri.StartsWith($"https://{Host}/", StringComparison.OrdinalIgnoreCase);
                e.State = ours && e.PermissionKind == CoreWebView2PermissionKind.Microphone
                    ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            };
            // Keep the window on our page: no navigating off to the open web from here.
            core.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith($"https://{Host}/")) e.Cancel = true; };
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.NavigationCompleted += (_, _) => { _pageReady = true; foreach (var s in _toSay) _ = core.ExecuteScriptAsync(s); _toSay.Clear(); };
            // The call is over (nobody answered, or everyone left): the page has said so, and the window goes away by itself.
            core.WebMessageReceived += (_, e) => { if (e.TryGetWebMessageAsString() == "close") Close(); };

            var hash = $"url={Uri.EscapeDataString(vt.Url)}&token={Uri.EscapeDataString(vt.Token)}&name={Uri.EscapeDataString(kidName)}&theme={Uri.EscapeDataString(theme)}" + (family ? "&room=family" : "") + $"&calling={Uri.EscapeDataString(calling)}";
            if (DemoOut is not null) core.NavigationCompleted += async (_, e) => await SaveDemoShotAsync(core, e);
            core.Navigate($"https://{Host}/voice.html#{hash}");
          }
          catch (Exception ex) when (DemoOut is not null) { File.WriteAllText(Path.Combine(DemoOut, "voice-page.txt"), ex.ToString()); }
        };
        Closed += (_, _) => Web.Dispose();   // leaving the window leaves the room
    }

    /// <summary>The page says who is being rung, with a ringing tone, until they come in or <see cref="Ended"/>.</summary>
    public void Calling(string name) { if (name.Length > 0) Say($"kidsPc.calling({System.Text.Json.JsonSerializer.Serialize(name)})"); }

    /// <summary>Someone he rang can't talk or didn't answer. With nobody else coming, the page closes the window after a moment.</summary>
    public void Ended(string text, bool last) => Say($"kidsPc.ended({System.Text.Json.JsonSerializer.Serialize(text)}, {(last ? "true" : "false")})");

    private void Say(string script)
    {
        if (_pageReady) _ = Web.CoreWebView2.ExecuteScriptAsync(script);
        else _toSay.Add(script);
    }

    private static readonly IntPtr HWND_BOTTOM = 1;
    private const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10;
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int cx, int cy, uint flags);

    /// <summary>Demo runs only (CI screenshots): where to save a picture of the page exactly as WebView2 drew it.</summary>
    private static string? DemoOut => App.DemoScene is null ? null : Environment.GetEnvironmentVariable("KIDSPC_DEMO_OUT");

    private static async Task SaveDemoShotAsync(CoreWebView2 core, CoreWebView2NavigationCompletedEventArgs e)
    {
        try
        {
            await Task.Delay(1500);   // fonts in, first paint done
            using (var f = File.Create(Path.Combine(DemoOut!, "voice-page.png")))
                await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, f);
            File.WriteAllText(Path.Combine(DemoOut!, "voice-page.txt"), $"navigation success={e.IsSuccess} status={e.WebErrorStatus}");
        }
        catch (Exception ex) { File.WriteAllText(Path.Combine(DemoOut!, "voice-page.txt"), ex.ToString()); }
    }

    private void DragWindow(object s, System.Windows.Input.MouseButtonEventArgs e) => DragMove();

    private void Minimise(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Leave(object s, RoutedEventArgs e) => Close();
}
