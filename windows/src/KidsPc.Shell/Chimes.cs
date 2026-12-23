using System.IO;
using System.Media;

namespace KidsPc.Shell;

/// <summary>The kid screen's own sounds, from Assets: a ring for a call, two notes for a message. Not Windows' event
/// sounds, which are silent on an account whose sound scheme is off. Windows plays one of these at a time per program,
/// so a message that lands while the phone rings stays quiet.</summary>
internal static class Chimes
{
    private static SoundPlayer? _ring;

    public static void Message()
    {
        if (_ring is not null) return;
        try { Load("message.wav").Play(); } catch { /* no sound device: the card still shows */ }
    }

    public static void Ring(bool on)
    {
        try
        {
            _ring?.Stop();
            _ring = null;
            if (!on) return;
            _ring = Load("ring.wav");
            _ring.PlayLooping();
        }
        catch { /* no sound device: the card still shows */ }
    }

    private static SoundPlayer Load(string file) => new(Path.Combine(AppContext.BaseDirectory, "Assets", file));
}
