using System.IO;
using System.Windows.Interop;

namespace KidsPc.Shell;

/// <summary>
/// A parent's pause closes nothing: his programs go down behind the lock screen with the sound off, and come back as they
/// were when a parent presses Resume. The helper decides what may stay open (Overtime.Paused); this only hides it.
/// </summary>
public partial class MainWindow
{
    // On disk, so that a kid screen that restarted during the pause still turns the sound back on after it.
    private static readonly string MutedFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KidsPc", "muted-by-pause.txt");

    private readonly List<IntPtr> _heldWindows = [];   // the front one first
    private bool _holding, _homeWasInFront;

    /// <summary>On every look while paused, because a game that was still starting can put its window up later.</summary>
    private void HoldPrograms()
    {
        if (App.DemoScene is not null) return;
        try
        {
            if (!_holding)
            {
                _holding = true;
                _homeWasInFront = IsActive;
                if (!Sound.Muted)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(MutedFile)!);
                    File.WriteAllText(MutedFile, "");
                    Sound.SetMuted(true);
                }
            }
            var down = OpenWindows.PutAllDown();
            _heldWindows.AddRange(down.Where(h => !_heldWindows.Contains(h)));
            if (down.Count > 0)
            {
                ShellLog.Write($"paused: {down.Count} program window(s) put behind the lock screen");
                OpenWindows.ForceToFront(new WindowInteropHelper(this).Handle);
            }
        }
        catch (Exception ex) { ShellLog.Write($"pause: {ex.Message}"); }
    }

    /// <summary>The game he was in gets the keyboard back, once its window has had a moment to come up.</summary>
    private async Task GiveFrontAsync(IntPtr window)
    {
        await Task.Delay(700);
        if (!_holding && !OpenWindows.IsHung(window)) OpenWindows.SwitchTo(window, minimiseIfInFront: false);
    }

    /// <summary>On every look while he may play; does nothing unless a pause just ended.</summary>
    private void BringProgramsBack()
    {
        if (App.DemoScene is not null) return;
        try
        {
            if (File.Exists(MutedFile)) { Sound.SetMuted(false); File.Delete(MutedFile); }
            if (!_holding) return;
            _holding = false;
            OpenWindows.BringBack(_heldWindows);
            ShellLog.Write($"pause over: {_heldWindows.Count} program window(s) back");
            var front = _homeWasInFront ? IntPtr.Zero : _heldWindows.FirstOrDefault();
            _heldWindows.Clear();
            if (_homeWasInFront) BringToFront();
            else if (front != IntPtr.Zero) _ = GiveFrontAsync(front);
        }
        catch (Exception ex) { ShellLog.Write($"pause over: {ex.Message}"); }
    }
}
