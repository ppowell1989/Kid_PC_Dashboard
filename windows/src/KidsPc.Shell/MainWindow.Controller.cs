using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace KidsPc.Shell;

/// <summary>
/// The kid screen with a game controller (or the arrow keys): a bright ring shows what is picked, the stick or D-pad
/// moves it, A presses it, B goes back.
///
/// Two ways in, one set of moves:
/// - Steam Controllers. They are not gamepads to Windows: outside a game, Steam's desktop layout turns the D-pad and
///   left stick into arrow keys, A into Enter and B into Esc. So the arrow keys, Enter and Esc drive the ring.
/// - Xbox controllers and everything else that speaks XInput, read here directly while this window is in front.
///
/// What can be picked is whatever is on top: an open panel, else the lock screen, else the home screen and the bar of
/// open programs. A step goes to the nearest button in that direction, by where things really are on the screen, so
/// new buttons work without being listed anywhere. The ring goes away when he uses the mouse.
/// </summary>
public partial class MainWindow
{
    private enum Pad { Up, Down, Left, Right, Press, Back }

    private readonly DispatcherTimer _padWatch = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _padRead = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(25) };
    private FrameworkElement? _picked;     // where the ring is; null: no ring
    private PadRing? _ring;
    private Rect _pickedAt = Rect.Empty;   // on the screen, in pixels: where to look when what was picked is gone
    private Rect _homeAt = Rect.Empty;     // the same for the home screen, to come back to after a panel, the mouse or a game
    private FrameworkElement? _padScope;
    private Point _mouseAt;

    private void StartController()
    {
        PreviewKeyDown += PadKeyDown;
        PreviewTextInput += (_, _) => { if (Keyboard.FocusedElement is TextBox t && _picked != t) DropRing(); };   // he is typing: Enter is the box's again
        PreviewMouseMove += (_, e) =>
        {
            // WPF also reports a "move" when things shift under a mouse that lies still.
            var at = e.GetPosition(this);
            if ((at - _mouseAt).Length > 6) { _mouseAt = at; DropRing(); }
        };
        Deactivated += (_, _) => DropRing();
        _padWatch.Tick += (_, _) => Safely(() => { KeepRing(); KeepFront(); });
        _padWatch.Start();
        _padRead.Tick += (_, _) => Safely(ReadXInput);
        _padRead.Start();
    }

    private DateTime _frontLook = DateTime.MinValue;
    private int _frontLost;

    /// <summary>The front belongs to a window nobody can see for a couple of seconds: take it back, or his controller (and
    /// keyboard) stays dead until he clicks something.</summary>
    private void KeepFront()
    {
        if (App.DemoScene is not null || DateTime.Now < _frontLook) return;
        _frontLook = DateTime.Now.AddSeconds(1);
        if (!OpenWindows.FrontIsLost()) { _frontLost = 0; return; }
        if (++_frontLost < 3) return;   // between two windows, or a game just starting, there is briefly none
        if (_frontLost == 3) ShellLog.Write("nothing on the screen had the keyboard: gave it back");
        if (_frontLost % 3 == 0 && _frontLost < 30) OpenWindows.FindFront(new System.Windows.Interop.WindowInteropHelper(this).Handle);
    }

    // ------------------------------------------------------------------ the keys a Steam Controller sends

    private void PadKeyDown(object s, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift)) != 0) return;
        var typing = Keyboard.FocusedElement as TextBox;
        Pad? pad = e.Key switch
        {
            Key.Up => Pad.Up, Key.Down => Pad.Down, Key.Left => Pad.Left, Key.Right => Pad.Right,
            Key.Enter => Pad.Press, Key.Escape => Pad.Back,
            Key.Space when typing is null && _picked is not null => Pad.Press,   // Y on a Steam Controller
            _ => null,
        };
        if (pad is not { } p) return;
        if (typing is not null && (_picked is null || _picked == typing))
        {
            // In a text box the keys are the box's own, except the ones it has no use for.
            if (p is Pad.Left or Pad.Right && typing.Text.Length > 0) return;
            if (p is Pad.Press && (typing.Text.Length > 0 || !KeyGuard.LastKeyWasSent)) return;
        }
        if (p is Pad.Press or Pad.Back && e.IsRepeat) { e.Handled = true; return; }   // held down: once is enough
        Safely(() => e.Handled = DoPad(p, "keys"));
    }

    /// <summary>A slip in here must never take his whole screen down: the mouse still works without the ring.</summary>
    private void Safely(Action act)
    {
        try { act(); }
        catch (Exception ex) { ShellLog.Write($"controller: {ex}"); DropRing(); }
    }

    // ------------------------------------------------------------------ moving, pressing, going back

    private string _padFrom = "";
    private DateTime _padLast = DateTime.MinValue;

    /// <summary>One press on the controller. False: nothing here to do with it, so the key goes where it always went.</summary>
    private bool DoPad(Pad p, string from)
    {
        // With Steam running, one press on an Xbox controller can arrive twice: from the controller and as a key from Steam.
        if (_padFrom.Length > 0 && from != _padFrom && DateTime.Now - _padLast < TimeSpan.FromMilliseconds(500)) return true;
        if (from != _padFrom) ShellLog.Write($"controller: moving by {from}{(from == "keys" ? KeyGuard.LastKeyWasSent ? " from Steam" : " from a keyboard" : "")}");
        _padFrom = from;
        _padLast = DateTime.Now;

        if (p is Pad.Back) return PadBack();
        var scope = PadScope();
        if (_picked is null || !InScope(_picked, scope))
        {
            var focused = Keyboard.FocusedElement as FrameworkElement;
            if (focused is TextBox box && InScope(box, scope))
            {
                if (p is Pad.Press) { StartTyping(box); return true; }
                Pick(box, scope);   // leave the text box from where it is
            }
            else
            {
                // Without a ring yet, the first press only shows where he is. The tour's own button is already picked.
                if (p is Pad.Press && scope == TourOverlay && focused is Button go && InScope(go, scope)) { PressPicked(go); return true; }
                return PickFirst(scope);
            }
        }
        if (p is Pad.Press) { PressPicked(_picked!); return true; }
        if (_picked is Slider volume && p is (Pad.Left or Pad.Right))
        {
            volume.Value += p is Pad.Left ? -5 : 5;
            return true;
        }
        if (Next(_picked!, p, scope) is { } next) Pick(next, scope);
        return true;
    }

    private void PressPicked(FrameworkElement e)
    {
        switch (e)
        {
            case TextBox box:
                StartTyping(box);
                break;
            case Button b:
                (new ButtonAutomationPeer(b).GetPattern(PatternInterface.Invoke) as IInvokeProvider)?.Invoke();
                break;
            default:   // a picture or clip in the chat
                e.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = MouseLeftButtonUpEvent });
                break;
        }
        Dispatcher.BeginInvoke(() => Safely(KeepRing), DispatcherPriority.Background);   // it may have opened or closed a panel
    }

    /// <summary>Puts the cursor in the box and, for a controller, Steam's on-screen keyboard with it.</summary>
    private void StartTyping(TextBox box)
    {
        box.Focus();
        box.CaretIndex = box.Text.Length;
        if (App.DemoScene is null && (_padFrom != "keys" || KeyGuard.LastKeyWasSent)) Launcher.ShowSteamKeyboard();
    }

    /// <summary>B: closes what is on top, else goes from "Get more games" back to his games.</summary>
    private bool PadBack()
    {
        var e = new RoutedEventArgs();
        var scope = PadScope();
        if (_bar?.CloseLists() == true) { }
        else if (scope == PictureBig) PressPicked(PictureBig);
        else if (scope == PicturePicker) ClosePicturePicker(this, e);
        else if (scope == ChatPanel) { if (_askingGroup) _ = CloseGroupAskAsync(); else ToggleChat(this, e); }
        else if (scope == StuckOverlay) CloseStuck(this, e);
        else if (scope == PowerOverlay) ClosePower(this, e);
        else if (scope == ThemeOverlay) CloseThemes(this, e);
        else if (scope == FriendsOverlay) CloseFriends(this, e);
        else if (scope == AskOverlay) CancelAsk(this, e);
        else if (scope == LockOverlay) return true;
        else if (scope == TourOverlay) TourBack(this, e);
        else if (CataloguePanel.Visibility == Visibility.Visible) ShowHome(this, e);
        else return false;
        Dispatcher.BeginInvoke(() => Safely(KeepRing), DispatcherPriority.Background);
        return true;
    }

    // ------------------------------------------------------------------ what can be picked

    /// <summary>The topmost thing on the screen, in the order the layers are stacked in MainWindow.xaml.</summary>
    private FrameworkElement PadScope()
    {
        if (_bar?.OpenList is { } list) return list;
        if (ChatOpen) return PictureBig.IsVisible ? PictureBig : PicturePicker.IsVisible ? PicturePicker : ChatPanel;
        foreach (var o in new FrameworkElement[] { StuckOverlay, PowerOverlay, ThemeOverlay, FriendsOverlay, AskOverlay, LockOverlay, TourOverlay })
            if (o.IsVisible) return o;
        return Root;
    }

    private List<FrameworkElement> Choices(FrameworkElement scope)
    {
        var found = new List<FrameworkElement>();
        if (scope == PictureBig) return [PictureBig];
        Collect(scope, found);
        if (scope == LockOverlay) Collect(LockChat, found);
        if (scope == Root && _bar is { IsVisible: true }) Collect(_bar, found);
        if (TimeWarningCard.Up is { } time) Collect(time, found);
        if (CallCard.Up is { } call) Collect(call, found);   // "Max is calling" floats over all of it
        return found;
    }

    private static void Collect(DependencyObject from, List<FrameworkElement> found)
    {
        if (from is UIElement { IsVisible: false } or UIElement { IsHitTestVisible: false } or ScrollBar) return;
        if (from is FrameworkElement e && (e is Button or TextBox or Slider || e.Cursor == Cursors.Hand))
        {
            if (e.IsEnabled && e.ActualWidth > 1) found.Add(e);
            return;   // nothing to pick inside a button
        }
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(from); i++) Collect(VisualTreeHelper.GetChild(from, i), found);
    }

    private bool InScope(FrameworkElement e, FrameworkElement scope) => e.IsVisible && Choices(scope).Contains(e);

    // ------------------------------------------------------------------ the ring

    private void Pick(FrameworkElement e, FrameworkElement scope)
    {
        if (e != _picked)
        {
            _ring?.Remove();
            _picked = e;
            _ring = PadRing.On(e);
        }
        _padScope = scope;
        if (Scroller(e) is not null)
        {
            e.BringIntoView(new Rect(-24, -24, e.ActualWidth + 48, e.ActualHeight + 48));   // with room for the ring
            UpdateLayout();
        }
        _pickedAt = OnScreen(e);
        if (scope == Root) _homeAt = _pickedAt;
        if (App.DemoScene is not null) TellTest(e);
    }

    /// <summary>Demo runs (CI): writes down what the ring is on, for tests/Controller.ps1 to check.</summary>
    private static void TellTest(FrameworkElement e)
    {
        if (Environment.GetEnvironmentVariable("KIDSPC_DEMO_OUT") is not { } dir) return;
        static string Words(DependencyObject d) => d is TextBlock t ? t.Text + " "
            : string.Concat(Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(d)).Select(i => Words(VisualTreeHelper.GetChild(d, i))));
        System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "picked.txt"), $"{e.GetType().Name} {e.Name} {Words(e)}".Trim());
    }

    private void DropRing()
    {
        _ring?.Remove();
        _ring = null;
        _picked = null;
    }

    /// <summary>While the ring is up: a panel opened or closed, or his tiles were redrawn (a game finished installing), so
    /// what was picked is gone or covered. The ring moves to the new panel's first button, or to what is nearest now.</summary>
    private void KeepRing()
    {
        if (_picked is null) return;
        var scope = PadScope();
        if (scope == _padScope && InScope(_picked, scope)) { _pickedAt = OnScreen(_picked); return; }
        if (scope != _padScope) { PickFirst(scope); return; }
        if (scope == TourOverlay && PickFirst(scope)) return;
        if (NearestTo(_pickedAt, Choices(scope)) is { } near) Pick(near, scope); else DropRing();
    }

    private static FrameworkElement? NearestTo(Rect spot, List<FrameworkElement> all) =>
        all.Where(InView).MinBy(c => (Middle(OnScreen(c)) - Middle(spot)).Length);

    private bool PickFirst(FrameworkElement scope)
    {
        var all = Choices(scope).Where(InView).ToList();
        FrameworkElement? first =
            scope == Root && !_homeAt.IsEmpty ? NearestTo(_homeAt, all)
            : scope == Root ? (CataloguePanel.IsVisible ? AskGameBox : HomeTiles.Children.OfType<FrameworkElement>().FirstOrDefault())
            : scope == TourOverlay ? Keyboard.FocusedElement as FrameworkElement
            : scope == PowerOverlay ? all.LastOrDefault()                      // "Never mind": A twice must not shut the PC down
            : scope == StuckOverlay ? StuckBack                                // ...nor close a game
            : scope == AskOverlay ? AskSend
            : scope == ChatPanel ? ChatBox
            : null;
        first = first is not null && all.Contains(first) ? first : all.FirstOrDefault(c => c is Button) ?? all.FirstOrDefault();
        if (first is null) { DropRing(); return false; }
        Pick(first, scope);
        return true;
    }

    // ------------------------------------------------------------------ which one is next

    /// <summary>The nearest choice that way. Things in the same scrolling list count even when they are scrolled off;
    /// anything else only when it can be seen.</summary>
    private FrameworkElement? Next(FrameworkElement from, Pad way, FrameworkElement scope)
    {
        var all = Choices(scope).Where(c => c != from).ToList();
        var list = Scroller(from);
        return (list is null ? null : Nearest(from, all.Where(c => Scroller(c) == list), way)) ?? Nearest(from, all.Where(c => InView(c)), way);
    }

    private static FrameworkElement? Nearest(FrameworkElement from, IEnumerable<FrameworkElement> all, Pad way)
    {
        var a = OnScreen(from);
        FrameworkElement? best = null;
        var least = double.MaxValue;
        foreach (var c in all)
        {
            var b = OnScreen(c);
            var ahead = way switch
            {
                Pad.Up => Middle(a).Y - Middle(b).Y, Pad.Down => Middle(b).Y - Middle(a).Y,
                Pad.Left => Middle(a).X - Middle(b).X, _ => Middle(b).X - Middle(a).X,
            };
            var upDown = way is Pad.Up or Pad.Down;
            var gap = way switch { Pad.Up => a.Top - b.Bottom, Pad.Down => b.Top - a.Bottom, Pad.Left => a.Left - b.Right, _ => b.Left - a.Right };
            if (ahead < 2 || gap < -(upDown ? Math.Min(a.Height, b.Height) : Math.Min(a.Width, b.Width)) / 2) continue;
            // How far it is off to the side; 0 when the two overlap that way.
            var side = upDown ? Math.Max(0, Math.Max(b.Left - a.Right, a.Left - b.Right)) : Math.Max(0, Math.Max(b.Top - a.Bottom, a.Top - b.Bottom));
            if (!upDown && side > 0) continue;   // sideways stays on the row
            var off = upDown ? Math.Abs(Middle(a).X - Middle(b).X) : Math.Abs(Middle(a).Y - Middle(b).Y);
            var far = Math.Max(0, gap) + 2 * side + 0.2 * off;
            if (far < least) { least = far; best = c; }
        }
        return best;
    }

    private static Point Middle(Rect r) => r.IsEmpty ? new Point() : new(r.X + r.Width / 2, r.Y + r.Height / 2);

    /// <summary>In screen pixels, because the bar and the call card are windows of their own.</summary>
    private static Rect OnScreen(FrameworkElement e) =>
        PresentationSource.FromVisual(e) is null ? Rect.Empty : new(e.PointToScreen(new Point()), e.PointToScreen(new Point(e.ActualWidth, e.ActualHeight)));

    private static ScrollViewer? Scroller(DependencyObject e)
    {
        for (var up = VisualTreeHelper.GetParent(e); up is not null; up = VisualTreeHelper.GetParent(up))
            if (up is ScrollViewer sv) return sv;
        return null;
    }

    /// <summary>Not scrolled out of sight.</summary>
    private static bool InView(FrameworkElement e)
    {
        if (Scroller(e) is not { } list) return true;
        var view = OnScreen(list);
        return !view.IsEmpty && view.Contains(Middle(OnScreen(e)));
    }

    // ------------------------------------------------------------------ Xbox controllers

    private readonly bool[] _padThere = new bool[4];
    private DateTime _padLook = DateTime.MinValue;
    private Pad? _padHeld;
    private DateTime _padAgain;
    private bool _padButtons, _noXInput;

    /// <summary>Reads the controllers while this window is in front (in a game the buttons are the game's).</summary>
    private void ReadXInput()
    {
        if (_noXInput) return;
        if (!IsActive) { _padHeld = null; _padButtons = true; return; }   // a button still down when he comes back presses nothing
        var look = DateTime.Now > _padLook;   // asking an empty slot is slow, so only every few seconds
        if (look) _padLook = DateTime.Now.AddSeconds(3);
        Pad? way = null;
        bool a = false, b = false;
        try
        {
            for (var i = 0; i < 4; i++)
            {
                if (!_padThere[i] && !look) continue;
                _padThere[i] = XInputGetState(i, out var st) == 0;
                if (!_padThere[i]) continue;
                const int far = 18000;
                int x = st.LX, y = st.LY;
                var sideways = Math.Abs(x) > Math.Abs(y);
                way ??= (st.Buttons & 1) != 0 ? Pad.Up : (st.Buttons & 2) != 0 ? Pad.Down : (st.Buttons & 4) != 0 ? Pad.Left : (st.Buttons & 8) != 0 ? Pad.Right
                    : sideways && x < -far ? Pad.Left : sideways && x > far ? Pad.Right : !sideways && y > far ? Pad.Up : !sideways && y < -far ? Pad.Down : null;
                a |= (st.Buttons & 0x1000) != 0;
                b |= (st.Buttons & 0x2000) != 0;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { _noXInput = true; return; }

        if (way is null) _padHeld = null;
        else if (way != _padHeld) { _padHeld = way; _padAgain = DateTime.Now.AddMilliseconds(420); DoPad(way.Value, "an Xbox controller"); }
        else if (DateTime.Now > _padAgain) { _padAgain = DateTime.Now.AddMilliseconds(130); DoPad(way.Value, "an Xbox controller"); }
        if ((a || b) && !_padButtons) DoPad(a ? Pad.Press : Pad.Back, "an Xbox controller");
        _padButtons = a || b;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState { public uint Packet; public ushort Buttons; public byte LT, RT; public short LX, LY, RX, RY; }

    [DllImport("xinput1_4.dll")] private static extern int XInputGetState(int index, out XInputState state);

    /// <summary>The ring itself: the theme's accent with a white line around it, so it shows on any game art. Never in the mouse's way.</summary>
    private sealed class PadRing : Adorner
    {
        private readonly AdornerLayer _layer;

        private PadRing(FrameworkElement on, AdornerLayer layer) : base(on) { _layer = layer; IsHitTestVisible = false; }

        public static PadRing? On(FrameworkElement e)
        {
            if (AdornerLayer.GetAdornerLayer(e) is not { } layer) return null;
            var ring = new PadRing(e, layer);
            layer.Add(ring);
            return ring;
        }

        public void Remove() => _layer.Remove(this);

        protected override void OnRender(DrawingContext dc)
        {
            var r = new Rect(AdornedElement.RenderSize);
            var round = Math.Min(20, r.Height / 2);
            r.Inflate(3, 3);
            var accent = (AdornedElement as FrameworkElement)?.TryFindResource("Accent") as Brush ?? Brushes.RoyalBlue;
            dc.DrawRoundedRectangle(null, new Pen(Brushes.White, 9), r, round, round);
            dc.DrawRoundedRectangle(null, new Pen(accent, 5), r, round, round);
        }
    }
}
