using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using KidsPc.Shared;
using Path = System.IO.Path;

namespace KidsPc.Shell;

/// <summary>
/// The welcome tour: how the home screen works, one step at a time, with everything dimmed except the part a step is
/// about. It ends by starting Portal 2, a good first game with keyboard and mouse, or with games to pick from if he doesn't have it.
///
/// From Christmas morning until New Year's Day it opens by itself, once per kid, with a "Merry Christmas" splash naming
/// him and his brothers. Finishing or skipping it remembers that in %LOCALAPPDATA%\KidsPc\tour.txt. If the PC restarts
/// halfway it starts over. Any other day it opens from Help ("Show me around again") without the Christmas part.
/// To rehearse Christmas on a real PC, make an empty file tour-rehearsal.txt next to tour.txt: the home screen plays it
/// once within seconds, with real games and buttons, and it still opens by itself on the day.
/// It gives him nothing he couldn't do already, and it steps aside for the lock screen and an open chat.
/// </summary>
public partial class MainWindow
{
    /// <param name="Targets">What stays lit (nothing: the card alone).</param>
    /// <param name="Catalogue">The step is about "Get more games", so that page is opened for it.</param>
    private sealed record TourStep(string Key, string Title, string Text, Func<IEnumerable<FrameworkElement>>? Targets = null,
        bool Catalogue = false, string? Try = null, Action? OnTry = null);

    private readonly DispatcherTimer _tourTick = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private List<TourStep> _tour = [];
    private int _tourAt = -1;          // -1: not running
    private bool _tourChristmas, _tourRehearsal, _tourHooked, _tourSeen;
    private string _tourSig = "", _sceneSig = "";

    private TourStep? TourNow => _tourAt >= 0 && _tourAt < _tour.Count ? _tour[_tourAt] : null;

    private static string TourSeenPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KidsPc", "tour.txt");

    private static string RehearsalPath => Path.Combine(Path.GetDirectoryName(TourSeenPath)!, "tour-rehearsal.txt");

    private static bool IsChristmas(DateTime d) => d is { Month: 12, Day: >= 25 } or { Month: 1, Day: 1 };

    /// <summary>Opens the tour by itself the first time he has the PC unlocked at Christmas.</summary>
    private void MaybeStartTour(Rules rules)
    {
        // The demo scene "tour" plays Christmas morning through this same path, so CI sees it open by itself.
        if (App.DemoScene is not (null or "tour")) return;
        var today = App.DemoScene is null ? DateTime.Now : new DateTime(2026, 12, 25, 7, 0, 0);
        if (_tourAt >= 0 || _state is not { Locked: false } || rules.Time.Locked) return;
        if (App.DemoScene is null && RehearsalAsked()) { StartTour(christmas: true, rehearsal: true, guided: true); return; }
        if (_tourSeen || !IsChristmas(today)) return;
        _tourSeen = true;   // look at the file once per start
        try { if (File.Exists(TourSeenPath)) return; } catch { return; }
        StartTour(christmas: true, guided: true);
    }

    /// <summary>Someone asked for a rehearsal. The file goes first, so one that can't be deleted never opens it over and over.</summary>
    private static bool RehearsalAsked()
    {
        try
        {
            if (!File.Exists(RehearsalPath)) return false;
            File.Delete(RehearsalPath);
            return true;
        }
        catch { return false; }
    }

    /// <param name="guided">Opened by itself on Christmas morning: every step to the end and into the game, with nothing to
    /// skip it (Patrick, 2026-12-24). Opened from Help he can leave whenever he likes.</param>
    private void StartTour(bool christmas, string? at = null, bool rehearsal = false, bool guided = false)
    {
        if (_state?.Rules is not { } rules) return;
        TourSkipAll.Visibility = TourSkipRest.Visibility = TourSkipGame.Visibility = guided ? Visibility.Collapsed : Visibility.Visible;
        _tourChristmas = christmas;
        _tourRehearsal = rehearsal;
        _tour = TourSteps(rules);
        if (App.DemoScene == "tour-picks") _tour[^1] = new("picks", "", "");   // the demo has Portal 2, so its picks need asking for
        _tourAt = Math.Max(0, _tour.FindIndex(s => s.Key == at));
        var brothers = (rules.Family ?? []).Select(f => f.Name).Append(rules.Kid.Name).Distinct().Order(StringComparer.CurrentCulture).ToList();
        TourNames.Text = $"{AndList(brothers)}!";
        TourHello.Text = $"Hi {rules.Kid.Name}! This is your very own gaming PC. " + (guided ? "Let's see how it works. It takes two minutes." : "Want to see how it works? It takes two minutes.");
        _bar?.HoldStores(guided);
        if (!_tourHooked) { _tourHooked = true; _tourTick.Tick += (_, _) => PlaceTour(); }
        _tourTick.Start();
        ShowTourStep();
    }

    private static string AndList(List<string> names) =>
        names.Count < 2 ? string.Concat(names) : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";

    /// <summary>The steps for this kid. Parts he doesn't have (no brother, no Skylight points) are left out.</summary>
    private List<TourStep> TourSteps(Rules rules)
    {
        var brothers = (rules.Family ?? []).Select(f => f.Name).ToList();
        var bro = brothers.Count > 0 ? AndList(brothers) : "";
        var steps = new List<TourStep>
        {
            new("hello", $"Hi, {rules.Kid.Name}!", "Here's how your PC works. It takes two minutes."),
            new("games", "These are your games",
                "Click one to play it. The game you played last is always first. If a game says it's downloading, it's on its way.", FirstTiles),
        };
        if (brothers.Count > 0)
            steps.Add(new("family", $"See what {bro} is doing".Replace(" and ", " or "),
                "When he's in a game you have too, press Join game to jump into the same one."
                + (rules.FamilyVoice ? " Press Talk to talk to each other while you play." : ""), () => People("brother")));
        var friends = FriendsNow(rules).Select(f => f.Name).ToList();
        steps.Add(new("chat", friends.Count > 0 ? "Your friends, Mom and Dad" : "Write to Mom and Dad",
            (friends.Count > 0
                ? $"Press Call to talk with {(friends.Count < 4 ? AndList(friends).Replace(" and ", " or ") : "a friend")} while you play, or Message to write. "
                : "Press Message to write to them. When they say yes to a friend, you'll find your friend here too. ")
            + "You can send pictures. Mom and Dad can read the chats.", () => [AllChats, .. People("friend"), .. People("parents")]));
        steps.Add(new("time", "Your time for today",
            $"Playing games and using the web uses it up. Looking around in here doesn't. When {rules.WarningMinutes} minutes are left you get a warning, so save your game. "
            + "Need longer? Press Ask for more time and Mom or Dad will see it.", () => [TimeCard, AskTimeButton]));
        if (rules.Points is { } p)
            steps.Add(new("points", "Your chore points",
                $"You earn these for chores on Skylight. {p.PricePoints} points buys {p.PriceMinutes} more minutes. You can also save them up for a new game.", () => [PointsCard]));
        steps.Add(new("more", "Want another game?",
            "Search for any game, or scroll down for ideas. Click one and press Ask Mom or Dad. If they say yes, it shows up in My games when it's ready.",
            () => [NavMore, SearchRow], Catalogue: true));
        steps.Add(new("web", "The web", "This opens Chrome. If a website won't open, a card pops up so you can ask Mom or Dad for it.", WebTile));
        steps.Add(new("themes", "Make it yours", "Pick how your PC looks. You can change it whenever you want.", () => [ThemesButton], Try: "Pick a look now",
            OnTry: () => OpenThemes(this, new RoutedEventArgs())));
        steps.Add(new("bar", "The bar at the bottom",
            "Home brings you back here from any game. Sound changes the volume and your headset. If something freezes, press Help, or hold Ctrl and Shift and press Esc. "
            + "When you're done for the day, press Power at the top.", () => [PowerButton]));
        // It ends in a game: straight into Portal 2 when he has it, else a few of his own to pick from.
        steps.Add(new(LearnGame(rules) is not null ? "keys" : "picks", "", ""));
        return steps;
    }

    /// <summary>The first row of game tiles.</summary>
    private IEnumerable<FrameworkElement> FirstTiles()
    {
        var tiles = HomeTiles.Children.OfType<FrameworkElement>().ToList();
        if (tiles.Count == 0) return [];
        var top = tiles[0].TranslatePoint(new Point(), HomeTiles).Y;
        return tiles.TakeWhile(t => Math.Abs(t.TranslatePoint(new Point(), HomeTiles).Y - top) < 20);
    }

    /// <summary>Cards in the "Friends and family" row: "brother", "friend" or "parents".</summary>
    private IEnumerable<FrameworkElement> People(string who) => FamilyCards.Children.OfType<FrameworkElement>().Where(c => c.Tag is string t && t == who);

    private IEnumerable<FrameworkElement> WebTile() => HomeTiles.Children.OfType<Button>().Where(b => b.Tag is "\uE774").Take(1);

    // ------------------------------------------------------------------ moving through it

    private void TourNext(object s, RoutedEventArgs e) { if (_tourAt < _tour.Count - 1) { _tourAt++; ShowTourStep(); } }
    private void TourBack(object s, RoutedEventArgs e) { if (_tourAt > 0) { _tourAt--; ShowTourStep(); } }
    private void TourSkip(object s, RoutedEventArgs e) => EndTour();
    private void TourTryIt(object s, RoutedEventArgs e) => TourNow?.OnTry?.Invoke();

    private void TourFromHelp(object s, RoutedEventArgs e)
    {
        if (LockOverlay.Visibility == Visibility.Visible) { StuckStatus.Text = "You can do that when the PC is unlocked."; return; }
        CloseStuck(s, e);
        if (ChatOpen) ToggleChat(s, e);
        StartTour(christmas: IsChristmas(DateTime.Now));
    }

    private void TourKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right)) return;
        e.Handled = true;
        if (e.Key == Key.Right) TourNext(s, e); else TourBack(s, e);
    }

    private void EndTour()
    {
        if (_tourChristmas && !_tourRehearsal && App.DemoScene is null)
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(TourSeenPath)!); File.WriteAllText(TourSeenPath, DateTime.Now.ToString("yyyy-MM-dd")); }
            catch { /* it opens once more next time */ }
        }
        _tourAt = -1;
        _bar?.HoldStores(false);
        _tourTick.Stop();
        TourOverlay.Visibility = Visibility.Collapsed;
        ClearScene();
        TourPickRows.Children.Clear();
        TourKeysTile.Content = null;
        ShowHome(this, new RoutedEventArgs());
        HomeScroll.ScrollToTop();
    }

    private void ShowTourStep()
    {
        if (TourNow is not { } step) return;
        if (step.Catalogue != (CataloguePanel.Visibility == Visibility.Visible))
        {
            if (step.Catalogue) ShowCatalogue(this, new RoutedEventArgs()); else ShowHome(this, new RoutedEventArgs());
        }
        HomeScroll.ScrollToTop();
        var splash = step.Key == "hello" && _tourChristmas;
        var picks = step.Key == "picks";
        var keys = step.Key == "keys";
        TourSplash.Visibility = splash ? Visibility.Visible : Visibility.Collapsed;
        TourPicks.Visibility = picks ? Visibility.Visible : Visibility.Collapsed;
        TourKeys.Visibility = keys ? Visibility.Visible : Visibility.Collapsed;
        TourCard.Visibility = splash || picks || keys ? Visibility.Collapsed : Visibility.Visible;
        TourScene.Visibility = _tourChristmas && (splash || picks || keys) ? Visibility.Visible : Visibility.Collapsed;
        if (TourScene.Visibility != Visibility.Visible) ClearScene();
        if (picks) BuildPicks();
        if (keys) BuildKeys();
        // "2 of 9" counts the steps that point at something, not the hello and the games at the end.
        TourCount.Text = _tourAt > 0 ? $"{_tourAt} of {_tour.Count(s => s.Targets is not null)}" : "";
        TourCount.Visibility = _tourAt > 0 ? Visibility.Visible : Visibility.Collapsed;
        TourTitle.Text = step.Title;
        TourText.Text = step.Text;
        TourTry.Content = step.Try;
        TourTry.Visibility = step.Try is null ? Visibility.Collapsed : Visibility.Visible;
        TourPrev.Visibility = _tourAt > 0 ? Visibility.Visible : Visibility.Collapsed;
        TourGo.Content = _tourAt == 0 ? "Show me around" : "Next";
        if (step.Key == "web") WebTile().FirstOrDefault()?.BringIntoView();
        _tourSig = "";
        UpdateLayout();
        PlaceTour();
        (splash ? TourStart : picks ? TourDone : keys ? TourKeysPlay : TourGo).Focus();
    }

    // ------------------------------------------------------------------ where things go

    /// <summary>Lights up what the step is about and puts the card next to it. Runs a few times a second while the tour is
    /// open, because the home screen moves underneath it (a game finishes installing, a message banner opens).</summary>
    private void PlaceTour()
    {
        if (TourNow is not { } step) return;
        var aside = LockOverlay.Visibility == Visibility.Visible || ChatOpen;
        TourOverlay.Visibility = aside ? Visibility.Collapsed : Visibility.Visible;
        if (aside) return;
        if (TourOverlay.ActualWidth < 10) TourOverlay.UpdateLayout();
        double w = TourOverlay.ActualWidth, h = TourOverlay.ActualHeight;
        if (w < 10 || h < 10) return;
        if (TourScene.Visibility == Visibility.Visible) DrawChristmas(w, h);

        var view = Bounds(HomeScroll);
        var lit = new List<Rect>();
        foreach (var t in step.Targets?.Invoke() ?? [])
        {
            if (!t.IsVisible || t.ActualWidth < 1) continue;
            var r = Bounds(t);
            if (HomeScroll.IsAncestorOf(t)) r.Intersect(view);   // only the part that isn't scrolled away
            if (!r.IsEmpty && r.Height > 8) { r.Inflate(8, 8); lit.Add(r); }
        }
        // Tiles side by side are lit as one strip.
        if (step.Key == "games" && lit.Count > 1) lit = [lit.Aggregate(Rect.Union)];

        TourCard.Measure(new Size(TourCard.Width, double.PositiveInfinity));
        var size = TourCard.DesiredSize with { Width = TourCard.Width };
        size.Height = Math.Max(size.Height - TourCard.Margin.Top - TourCard.Margin.Bottom, 120);
        var sig = $"{_tourAt}|{w}x{h}|{size.Height:0}|{string.Join("|", lit)}";
        if (sig == _tourSig) return;
        _tourSig = sig;

        Geometry dim = new RectangleGeometry(new Rect(0, 0, w, h));
        TourRings.Children.Clear();
        foreach (var r in lit)
        {
            dim = new CombinedGeometry(GeometryCombineMode.Exclude, dim, new RectangleGeometry(r, 18, 18));
            var ring = new Rectangle { Width = r.Width, Height = r.Height, RadiusX = 18, RadiusY = 18, StrokeThickness = 4 };
            ring.SetResourceReference(Shape.StrokeProperty, "Accent");
            Place(ring, r.X, r.Y);
            TourRings.Children.Add(ring);
        }
        TourDim.Data = dim;
        var at = CardSpot(step.Key, lit, size, w, h);
        TourCard.Margin = new Thickness(at.X, at.Y, 0, 0);
    }

    private Rect Bounds(FrameworkElement e) => e.TransformToVisual(TourOverlay).TransformBounds(new Rect(0, 0, e.ActualWidth, e.ActualHeight));

    /// <summary>Below what is lit, else above it, else beside it, else the middle. Never over it if there is room.</summary>
    private static Point CardSpot(string step, List<Rect> lit, Size card, double w, double h)
    {
        const double gap = 20, edge = 32;
        double X(double x) => Math.Max(edge, Math.Min(x, w - card.Width - edge));
        double Y(double y) => Math.Max(edge, Math.Min(y, h - card.Height - edge));
        if (step == "bar") return new Point((w - card.Width) / 2, h - card.Height - 24);   // right above the bar itself
        if (lit.Count == 0) return new Point((w - card.Width) / 2, (h - card.Height) / 2);
        var all = lit.Aggregate(Rect.Union);
        var x = X(all.X + (all.Width - card.Width) / 2);
        if (all.Bottom + gap + card.Height + edge <= h) return new Point(x, all.Bottom + gap);
        if (all.Top - gap - card.Height >= edge) return new Point(x, all.Top - gap - card.Height);
        if (all.Left - gap - card.Width >= edge) return new Point(all.Left - gap - card.Width, Y(all.Y));
        if (all.Right + gap + card.Width + edge <= w) return new Point(all.Right + gap, Y(all.Y));
        return new Point(x, h - card.Height - edge);
    }

    // ------------------------------------------------------------------ keyboard and mouse

    /// <summary>Portal 2, when it is on his PC: a good game for learning keyboard and mouse. It starts slowly, teaches
    /// looking and walking one at a time, and has a two-player part.</summary>
    private Game? LearnGame(Rules rules) =>
        rules.Games.FirstOrDefault(g => g is { Launcher: "steam", LaunchRef: "620" } && _state!.InstalledGameIds.Contains(g.Id));

    private void BuildKeys()
    {
        TourKeyRows.Children.Clear();
        if (_state?.Rules is not { } rules || LearnGame(rules) is not { } game) { TourKeysTile.Content = null; return; }
        TourKeysSub.Text = $"It's {game.Title}, a puzzle game that starts slowly, so you have time to learn keyboard and mouse. Here are the moves.";
        var brothers = (rules.Family ?? []).Select(f => f.Name).ToList();
        TourKeysCoop.Text = $"Once you know the moves, try the two-player part with {(brothers.Count > 0 ? AndList(brothers).Replace(" and ", " or ") : "a friend")}.";
        TourKeysPlay.Content = $"Play {game.Title}";
        var tile = Tile($"{game.Title}\nClick to play it now", () => PlayLearnGame(this, new RoutedEventArgs()), image: game.ImageUrl);
        tile.Margin = new Thickness(0);
        TourKeysTile.Content = tile;
        // The game's own default controls.
        KeyRow("Walk", "W", "A", "S", "D");
        KeyRow("Look around", "Mouse");
        KeyRow("Make a portal", "Left click", "Right click");
        KeyRow("Jump", "Space");
        KeyRow("Pick things up", "E");
    }

    private void PlayLearnGame(object s, RoutedEventArgs e)
    {
        var game = _state?.Rules is { } rules ? LearnGame(rules) : null;
        EndTour();
        if (game is not null && Launcher.LaunchGame(game))
        {
            StatusLine.Text = $"Starting {game.Title}. It can take a minute the first time.";
            _statusHold = DateTimeOffset.Now.AddSeconds(30);
        }
    }

    /// <summary>One line of the controls: the keys as keycaps, then what they do.</summary>
    private void KeyRow(string does, params string[] keys)
    {
        var caps = new StackPanel { Orientation = Orientation.Horizontal, Width = 325 };
        foreach (var k in keys)
        {
            var name = new TextBlock { Text = k, FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            name.SetResourceReference(TextBlock.FontFamilyProperty, "Display");
            name.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            var cap = new Border
            {
                Child = name, MinWidth = 42, Height = 40, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(0, 0, 8, 0),
                CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(2, 2, 2, 5),   // thicker below, like a real key
            };
            cap.SetResourceReference(Border.BackgroundProperty, "Well");
            cap.SetResourceReference(Border.BorderBrushProperty, "Thumb");
            caps.Children.Add(cap);
        }
        var words = new TextBlock { Text = does, FontSize = 20, VerticalAlignment = VerticalAlignment.Center };
        words.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        TourKeyRows.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 9), Children = { caps, words } });
    }

    // ------------------------------------------------------------------ what to play first

    /// <summary>Good first games, best first: part of the title, a few words about it, and whether it is one to play with
    /// others. Only games that are on his PC are shown, so this list gives him nothing a parent hasn't approved.</summary>
    private static readonly (string Title, string Words, bool Together)[] FirstGames =
    [
        ("Human Fall Flat", "Wobbly people, silly puzzles", true),
        ("Minecraft Dungeons", "Fight mobs and find treasure", true),
        ("Unrailed", "Build the track before the train", true),
        ("Overcooked", "Cook together, panic together", true),
        ("Skywalker Saga", "Star Wars, all in LEGO", false),
        ("Slime Rancher", "Catch and raise bouncy slimes", false),
        ("Sonic Mania", "Run fast, grab rings", false),
        ("Portal 2", "Puzzles with a portal gun", false),
        ("Spyro", "You are a small purple dragon", false),
        ("Harry Potter", "Go to Hogwarts in LEGO", false),
        ("Minecraft", "Build anything you can think of", true),
        ("Astroneer", "Explore and dig up planets", true),
        ("Grounded", "Tiny you, giant backyard", true),
        ("PlateUp", "Run your own restaurant", true),
        ("Shredder's Revenge", "Ninja Turtles take on Shredder", true),
        ("Terraria", "Dig, build and fight bosses", true),
        ("Core Keeper", "Dig out a huge cave", true),
        ("Fall Guys", "Race through silly obstacles", true),
        ("Rocket League", "Soccer with rocket cars", true),
        ("Brawlhalla", "Quick fights with friends", true),
        ("Kerbal", "Build rockets and launch them", false),
        ("Stardew Valley", "Grow your own farm", false),
    ];

    private void BuildPicks()
    {
        TourPickRows.Children.Clear();
        var rules = _state?.Rules;
        var mine = rules?.Games.Where(g => _state!.InstalledGameIds.Contains(g.Id)).ToList() ?? [];
        static string Plain(string t) => new(t.Where(c => char.IsLetterOrDigit(c)).Select(char.ToLowerInvariant).ToArray());
        var used = new HashSet<int>();
        List<(Game Game, string Words)> together = [], alone = [];
        foreach (var (title, words, withOthers) in FirstGames)
        {
            // The shortest match, so "Minecraft" finds Minecraft itself. A game is offered once.
            var g = mine.Where(m => !used.Contains(m.Id) && Plain(m.Title).Contains(Plain(title))).OrderBy(m => m.Title.Length).FirstOrDefault();
            if (g is null) continue;
            used.Add(g.Id);
            (withOthers ? together : alone).Add((g, words));
        }
        // Nothing we know: his own games, as they are.
        if (used.Count == 0) alone = mine.Take(4).Select(g => (g, "Play")).ToList();
        var brothers = (rules?.Family ?? []).Select(f => f.Name).ToList();
        AddPicks(brothers.Count > 0 ? $"Fun with {AndList(brothers)}" : "Fun with a friend", together);
        AddPicks("Fun on your own", alone);
        TourPicksSub.Text = TourPickRows.Children.Count > 0
            ? "These are on your PC already. Click one to start it."
            : "Your games are still downloading. They show up in My games as soon as they're ready.";
    }

    private void AddPicks(string heading, List<(Game Game, string Words)> picks)
    {
        if (picks.Count == 0) return;
        var head = new TextBlock { Text = heading, FontSize = 23, Margin = new Thickness(0, 0, 0, 12) };
        head.SetResourceReference(TextBlock.FontFamilyProperty, "Display");
        head.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (g, words) in picks.Take(4))
            row.Children.Add(Tile($"{g.Title}\n{words}", () => { EndTour(); Launcher.LaunchGame(g); }, image: g.ImageUrl, small: true));
        Recolour(row);
        TourPickRows.Children.Add(head);
        TourPickRows.Children.Add(row);
    }
}
