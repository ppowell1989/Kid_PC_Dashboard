using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KidsPc.Shared;

namespace KidsPc.Shell;

public partial class MainWindow : Window
{
    private readonly IHelper _helper = App.DemoScene is null ? new PipeHelper() : new DemoHelper(App.DemoScene);
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(5) };
    private ShellState? _state;
    private bool _warnedToday;
    private VoiceWindow? _voice;
    private readonly HashSet<int> _dismissed = [];
    private int _shownMessage = -1;

    public MainWindow()
    {
        InitializeComponent();
        CoverWholeScreen();
        _poll.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) =>
        {
            DrawBackdrop(); StartTaskBar(); StartStuck(); await RefreshAsync(); _poll.Start(); StartChat(); StartCalls();
            if (App.DemoScene is { } scene) await ShowDemoSceneAsync(scene);
        };
        SizeChanged += (_, _) => DrawBackdrop();
        Closed += (_, _) => _voice?.Close();   // the voice window has no owner any more, so it would outlive the shell
        Theme.Changed += OnThemeChanged;
        Launcher.Failed += (what, ex) => Dispatcher.Invoke(() => CouldNotStart(what, ex));
    }

    /// <summary>Alt+F4 (or anything else asking the home screen to close) does nothing: this window is his whole
    /// desktop. It closes when Windows signs him out or shuts down, and in a demo run.</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (App.DemoScene is null && !App.Ending) e.Cancel = true;
        base.OnClosing(e);
    }

    private readonly HashSet<string> _nudged = [];
    private DateTimeOffset _tidyUntil = DateTimeOffset.MinValue;
    private readonly Dictionary<string, DateTimeOffset> _keepUp = [];   // store -> until when its windows stay up (a message came while it was in front)

    /// <summary>While the PC is putting a game on by itself (and for a while after it started a store to do it), store
    /// windows that pop up are hidden so they can't cover his screen. See <see cref="StrayWindows"/>.</summary>
    private void TidyStoreWindows()
    {
        if (App.DemoScene is not null || _state is null) return;
        foreach (var k in _keepUp.Where(kv => DateTimeOffset.Now > kv.Value).Select(kv => kv.Key).ToList()) _keepUp.Remove(k);
        var signIn = (_state.SignInNeeded ?? []).Concat(_keepUp.Keys).Distinct().ToList();
        var busy = (_state.Installing?.Count ?? 0) > 0 || DateTimeOffset.Now < _tidyUntil;
        var hisOwn = DateTimeOffset.Now - Launcher.KidOpenedStoreAt < TimeSpan.FromMinutes(3);
        try
        {
            if (busy && !hisOwn) StrayWindows.Tidy(signIn);
            else
            {
                StrayWindows.ShowAgain(signIn);
                StrayWindows.MarkInUse();   // also while nothing installs: what he has open now must survive the next install
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"tidy failed: {ex.Message}"); }
    }

    private async Task RefreshAsync()
    {
        TimeZoneInfo.ClearCachedData();   // the helper may have just set the PC to the family's time zone
        Clock.Text = DateTime.Now.ToString("dddd h:mm tt");
        try
        {
            _state = await _helper.GetAsync<ShellState>(new PipeRequest("state"));
            foreach (var n in _state?.Nudges ?? [])
                if (_nudged.Add(n.Id))
                {
                    // Steam or Battle.net, started as him, so a game a parent approved installs by itself. Off the screen's
                    // thread: starting a Store app can wait minutes, and the home screen must draw meanwhile.
                    _ = Task.Run(() => Launcher.RunNudge(n));
                    _tidyUntil = DateTimeOffset.Now.AddMinutes(10);
                }
            TidyStoreWindows();
        }
        catch (Exception)
        {
            // Helper not answering: the helper is what enforces, so fail closed.
            ShowLock("The PC is starting up", "Give it a minute. If this stays, ask Mom or Dad.", canAsk: false);
            _ = RefreshSoonAsync();
            return;
        }
        Render();
    }

    private void Render()
    {
        if (_state?.Rules is not { } rules)
        {
            ShowLock("Waiting for the home server", "Ask Mom or Dad if this doesn't go away.", canAsk: false);
            _ = RefreshSoonAsync();
            return;
        }
        var t = rules.Time;
        Greeting.Text = $"Hi, {rules.Kid.Name}!";
        TimeLeft.Text = t.MinutesLeft >= 60 ? $"{t.MinutesLeft / 60}h {t.MinutesLeft % 60}m" : $"{t.MinutesLeft}m";
        ShowFuel(t);
        SetTicker(rules.Kid.Name);
        if (!_state.HubReachable) StatusLine.Text = "Can't reach the home server. Your time is still counting down.";
        else if (DateTimeOffset.Now > _statusHold) StatusLine.Text = "";

        if (t.Warn)
        {
            WarningText.Text = $"{t.MinutesLeft} minute{(t.MinutesLeft == 1 ? "" : "s")} left. Time to find a place to save.";
            WarningBanner.Visibility = Visibility.Visible;
            if (!_warnedToday) { _warnedToday = true; BringToFront(); }   // pull the shell in front of the game once so the warning is seen
        }
        if (!t.Warn) { WarningBanner.Visibility = Visibility.Collapsed; if (t.MinutesLeft > rules.WarningMinutes) _warnedToday = false; }
        ShowGrace();

        var msg = _state.Messages?.LastOrDefault(m => !_dismissed.Contains(m.Id));
        if (msg is not null)
        {
            MessageText.Text = LockMessage.Text = $"{msg.From}: {msg.Text}";
            MessageBanner.Visibility = LockMessage.Visibility = Visibility.Visible;
            if (_shownMessage != msg.Id)
            {
                _shownMessage = msg.Id;
                // Once per message. A parent's message usually brings the home screen to the front so it is seen. But
                // with Steam, Battle.net or Epic in front, someone is likely typing a sign-in there (the message may be
                // the very code it asks for): covering the store hides it with no taskbar to get it back. Then the
                // message floats in a card over the store instead, and that store's windows are kept up.
                if (App.DemoScene is null && SafeInFront() is { } store)
                {
                    _keepUp[store] = DateTimeOffset.Now.AddMinutes(15);
                    var id = msg.Id;
                    ChatToast.Show(this, $"Message from {msg.From}", msg.Text, () => ForgetMessage(id), stay: true);
                }
                else BringToFront();
            }
        }
        else
        {
            MessageBanner.Visibility = LockMessage.Visibility = Visibility.Collapsed;
        }

        if (_state.Locked && !t.Locked && _state.HubReachable)
        {
            // The helper has fresh rules that say "not locked" but hasn't applied them yet (it starts out locked
            // at sign-in). Don't tell him his time is up or offer to ask for more: it clears in a few seconds.
            ShowLock("Getting things ready", "One moment.", canAsk: false);
            _ = RefreshSoonAsync();
        }
        else if (_state.Locked)
        {
            var pending = rules.PendingRequests.Any(r => r.Kind == "time");
            var title = t.LockReason switch
            {
                "bedtime" => "It's bedtime", "paused" => "Mom or Dad paused the PC",
                "outside_hours" => "It's not play time right now", _ => "Time's up for today",
            };
            var sub = pending ? "Your request was sent. Waiting for Mom or Dad." : "You can ask for a little more time.";
            if (t.LockReason == "outside_hours" && !pending && NextPlayText(t.NextPlay) is { } next) sub = $"Play time starts {next}. {sub}";
            ShowLock(title, sub);
            _voice?.Close();
        }
        else
        {
            LockOverlay.Visibility = Visibility.Collapsed;
            Topmost = StuckOverlay.Visibility == Visibility.Visible;   // "Something stuck?" stays above a frozen game
            _bar?.SetLocked(false);
        }

        _bar?.SetStores(rules.ManagedApps);
        _bar?.SetNetwork(_state.HubReachable);
        ShowPoints(rules);
        BuildHomeTiles(rules);
        BuildFamily(rules);
        BuildCatalogue(rules);
        TellOpenedSites(rules);
        MaybeStartTour(rules);
    }

    private DateTimeOffset? _graceTold;

    /// <summary>Time ran out mid-game and the game has a few minutes to finish: say so on the banner, on the bar,
    /// and once in a corner card over the game (which doesn't take the keyboard from it).</summary>
    private void ShowGrace()
    {
        if (_state?.GraceUntil is not { } until || _state.Locked) return;
        var words = $"Time's up! Finish your match or save. The game closes at {until.LocalDateTime:h:mm tt}.";
        WarningText.Text = words;
        WarningBanner.Visibility = Visibility.Visible;
        var left = Math.Max(0, (int)Math.Ceiling((until - DateTimeOffset.Now).TotalMinutes));
        _bar?.SetTime($"Finish up: {left}m", "FuelEmpty", raw: true);
        if (_graceTold == until) return;
        _graceTold = until;
        ChatToast.Show(this, "Time's up", words, () => { }, stay: false);
    }

    /// <summary>"at 3:30 PM", "tomorrow at 3:30 PM" or "on Saturday at 9:00 AM", from the hub's next_play.</summary>
    private static string? NextPlayText(string? iso)
    {
        if (string.IsNullOrEmpty(iso) || !DateTimeOffset.TryParse(iso, out var at)) return null;
        var days = (at.Date - DateTime.Today).Days;   // the hub and the PC share the family's time zone
        var clock = at.ToString("h:mm tt");
        return days <= 0 ? $"at {clock}" : days == 1 ? $"tomorrow at {clock}" : $"on {at:dddd} at {clock}";
    }

    private bool _refreshingSoon;

    /// <summary>One extra look at the helper in 2 seconds, instead of waiting for the next regular poll.</summary>
    private async Task RefreshSoonAsync()
    {
        if (_refreshingSoon || App.DemoScene is not null) return;
        _refreshingSoon = true;
        try { await Task.Delay(2000); await RefreshAsync(); }
        finally { _refreshingSoon = false; }
    }

    /// <param name="canAsk">Show the "ask for more time" buttons. Only when time, bedtime or a pause is the reason.</param>
    private void ShowLock(string title, string sub, bool canAsk = true)
    {
        LockTitle.Text = title;
        LockSub.Text = sub;
        LockAsk.Visibility = canAsk ? Visibility.Visible : Visibility.Collapsed;
        if (!canAsk) LockStatus.Text = "";
        LockOverlay.Visibility = Visibility.Visible;
        SiteCard.Shut();
        _bar?.SetLocked(true);   // nothing to switch to while locked
        Topmost = true;      // stay above games while locked
        Activate();
    }

    // ------------------------------------------------------------------ tiles

    private string _homeSig = "", _catalogueSig = "";

    private void BuildHomeTiles(Rules rules)
    {
        // What he played most recently first, then games that are new to him, then the rest by name.
        var installed = rules.Games.Where(g => _state!.InstalledGameIds.Contains(g.Id))
            .OrderByDescending(g => g.LastPlayed ?? "", StringComparer.Ordinal).ThenByDescending(g => g.New).ThenBy(g => g.Title).ToList();
        // Games a parent approved that are still being put on the PC show here too, with what is happening and a bar,
        // so he can see it coming (and so can a parent standing behind him).
        var coming = _state!.Installing ?? [];
        var percent = _state.InstallPercent ?? [];
        var onTheWay = rules.Games.Where(g => coming.ContainsKey(g.Id) && !_state.InstalledGameIds.Contains(g.Id)).ToList();
        // Only rebuild when something changed, so a tile doesn't lose its hover glow every time the shell polls.
        var sig = string.Join("|", installed.Select(g => $"{g.Id}:{g.Title}:{g.ImageUrl}:{PlayedCaption(g)}:{g.Together}")) + $"|friends:{CanCallAnyone(rules)}|"
            + string.Join("|", onTheWay.Select(g => $"{g.Id}:{coming[g.Id]}:{percent.GetValueOrDefault(g.Id, -1)}"));
        if (sig == _homeSig && HomeTiles.Children.Count > 0) return;
        _homeSig = sig;
        HomeTiles.Children.Clear();
        foreach (var g in installed)
            HomeTiles.Children.Add(Tile($"{g.Title}\n{PlayedCaption(g)}{TogetherCaption(g)}", () => Launcher.LaunchGame(g), image: g.ImageUrl, accentCaption: g.New && string.IsNullOrEmpty(g.LastPlayed)));
        foreach (var g in onTheWay)
        {
            var words = coming[g.Id];
            var tile = Tile($"{g.Title}\n{words}", () => StatusLine.Text = ComingText(g, words), image: g.ImageUrl,
                percent: percent.TryGetValue(g.Id, out var p) ? p : null);
            tile.Opacity = 0.8;
            HomeTiles.Children.Add(tile);
        }
        HomeTiles.Children.Add(Tile("Web\nChrome", () => Launcher.LaunchChrome(), glyph: "\uE774"));
        HomeTiles.Children.Add(Tile("Chat with a friend\nCall or message", OpenFriends, enabled: CanCallAnyone(rules), glyph: "\uE720"));
        Recolour(HomeTiles);
    }

    /// <summary>The small line under a game on his home screen: "New!", "Played today", "Played Tuesday", or "Play".</summary>
    private static string PlayedCaption(Game g)
    {
        if (string.IsNullOrEmpty(g.LastPlayed) || !DateTimeOffset.TryParse(g.LastPlayed, out var at))
            return g.New ? "New!" : "Play";
        var days = (DateTime.Today - at.LocalDateTime.Date).Days;   // the hub and the PC share the family's time zone
        return days <= 0 ? "Played today" : days == 1 ? "Played yesterday" : days < 7 ? $"Played {at.LocalDateTime:dddd}" : "Play";
    }

    /// <summary>How he can play it with his brother or a friend, added to the tile's small line ("" when it's one player).</summary>
    private static string TogetherCaption(Game g) => g.Together switch
    {
        "online" => "\nPlay together online",
        "same_screen" => "\nSame screen",
        _ => "",
    };

    private void BuildCatalogue(Rules rules)
    {
        BuildAsked(rules);
        var notInstalled = rules.Games.Where(g => !_state!.InstalledGameIds.Contains(g.Id)).ToList();
        // A game a parent approved installs by itself: its tile says how far along it is instead of "Install".
        var coming = _state!.Installing ?? [];
        string Caption(Game g) => coming.TryGetValue(g.Id, out var c) ? c : "Install";
        var sig = string.Join("|", notInstalled.Select(g => $"{g.Id}:{g.Title}:{g.ImageUrl}:{Caption(g)}"));
        if (sig == _catalogueSig && (CatalogueTiles.Children.Count > 0 || notInstalled.Count == 0)) return;
        _catalogueSig = sig;
        CatalogueTiles.Children.Clear();
        foreach (var g in notInstalled)
            CatalogueTiles.Children.Add(Tile($"{g.Title}\n{Caption(g)}", async () => await GetGameAsync(g), image: g.ImageUrl, small: true));
        ReadyPanel.Visibility = notInstalled.Count > 0 ? Visibility.Visible : Visibility.Collapsed;   // everything approved is on his PC already
        Recolour(CatalogueTiles);
    }

    /// <summary>A tap on one of his games that isn't on the PC yet: say how far along it is, or start the install.</summary>
    private async Task GetGameAsync(Game g)
    {
        if (_state?.Installing is { } coming && coming.TryGetValue(g.Id, out var words))
        {
            // Minecraft goes on only with one press at the PC (Install in the Store or the launcher). After 30 minutes
            // the helper calls it stuck and the tile said "needs Mom or Dad" with nothing open (Adam's and Barrett's
            // PCs, 2026-12-18): a tap opens the launcher (or its Store page) again, so the press can happen.
            if (g.Launcher == "minecraft" && Launcher.OpenStore("minecraft", "the Minecraft Launcher"))
            {
                StatusLine.Text = $"Opening Minecraft. Press {(g.LaunchRef.Equals("java", StringComparison.OrdinalIgnoreCase) ? "Play" : "Install")} there to get {g.Title}.";
                return;
            }
            StatusLine.Text = ComingText(g, words);
            return;
        }
        await InstallAsync(g);
    }

    /// <summary>A search result that is already one of his games: plays it, or says how its install is going. Never asks.</summary>
    private Button HisGameTile(GameHit hit, Game g)
    {
        bool Here() => _state!.InstalledGameIds.Contains(g.Id);
        var caption = Here() ? "On your PC \u00B7 Play" : _state!.Installing?.GetValueOrDefault(g.Id) ?? "Ready for you \u00B7 Install";
        return Tile($"{hit.Name}\n{caption}", async () =>
        {
            if (Here()) Launcher.LaunchGame(g);
            else await GetGameAsync(g);
        }, image: string.IsNullOrEmpty(hit.ImageUrl) ? g.ImageUrl : hit.ImageUrl, small: true, accentCaption: true);
    }

    /// <summary>What a tap on a game that's on its way tells him.</summary>
    private static string ComingText(Game g, string words) => words switch
    {
        "Waiting for Mom or Dad" => $"{g.Title} needs Mom or Dad before it can finish. They've been told.",
        _ when words.StartsWith("Downloading") => $"{g.Title} is downloading ({words[12..]}). It turns into Play when it's done.",
        _ => $"{g.Title} is on its way: {words.ToLowerInvariant()}. It turns into Play when it's ready.",
    };

    private static readonly Dictionary<string, ImageSource?> Art = [];

    /// <summary>Game art (the Steam store header for Steam games), loaded once per URL and kept for the session.</summary>
    private static ImageSource? LoadArt(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (Art.TryGetValue(url, out var cached)) return cached;
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.UriSource = new Uri(url);
            img.DecodePixelWidth = 600;
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DownloadFailed += (_, _) => Art[url] = null;
            img.EndInit();
            return Art[url] = img;
        }
        catch { return Art[url] = null; }
    }

    /// <summary>A tile: art (or an icon on a poster colour) on top, the name on a plate below.
    /// A second line in <paramref name="text"/> becomes the small coloured caption, e.g. "Portal 2\nInstall".</summary>
    /// <param name="small">The smaller tile used on "Get more games", so more fit on a row.</param>
    /// <param name="accentCaption">Draw the caption in the accent colour ("New!").</param>
    private static Button Tile(string text, Action onClick, bool enabled = true, string? image = null, string? glyph = null, int? percent = null,
        bool small = false, bool accentCaption = false)
    {
        var art = LoadArt(image);
        var lines = text.Split('\n', 2);
        var plate = new StackPanel();
        plate.Children.Add(new TextBlock
        {
            Text = lines[0], FontSize = small ? 18 : 20,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.Wrap, MaxHeight = 50, LineHeight = 24,
        });
        ((TextBlock)plate.Children[0]).SetResourceReference(TextBlock.FontFamilyProperty, "TileTitleFont");
        if (lines.Length > 1)
        {
            plate.Children.Add(new TextBlock
            {
                Text = lines[1].Replace("\n", "  \u2022  "), FontSize = small ? 14 : 15, Margin = new Thickness(0, 1, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis, Tag = accentCaption ? "accent" : null,
            });
            ((TextBlock)plate.Children[1]).SetResourceReference(TextBlock.ForegroundProperty, accentCaption ? "Accent" : "Muted");
        }
        if (percent is { } pct)
        {
            var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = pct, Height = 6, Margin = new Thickness(0, 6, 0, 0), BorderThickness = new Thickness(0) };
            bar.SetResourceReference(ForegroundProperty, "Accent");
            bar.SetResourceReference(BackgroundProperty, "Line");
            plate.Children.Add(bar);
        }
        var b = new Button
        {
            Content = plate,
            IsEnabled = enabled,
        };
        b.SetResourceReference(StyleProperty, "Tile");
        if (small) { b.Width = 262; b.Height = 200; b.Margin = new Thickness(0, 0, 18, 18); }
        if (art is not null) b.Background = new ImageBrush(art) { Stretch = Stretch.UniformToFill };
        else b.Tag = glyph ?? "\uE7FC";   // no art: a game controller
        if (art is BitmapImage { IsDownloading: true } pending)
            pending.DownloadFailed += (_, _) => NoArt(b, glyph);   // a picture that won't load: the plain tile, not an empty one
        b.Click += (_, _) => onClick();
        return b;
    }

    /// <summary>Turns a tile whose picture failed to load into the plain tile: the theme's poster colour and a game controller.</summary>
    private static void NoArt(Button b, string? glyph)
    {
        b.Tag = glyph ?? "\uE7FC";
        var posters = b.TryFindResource("PosterColours") as Color[] ?? [Color.FromRgb(0x3D, 0x6B, 0xF5)];
        var c = posters[(int)((uint)(b.Content?.GetHashCode() ?? 0) % (uint)posters.Length)];
        var light = Color.FromRgb((byte)(c.R + (255 - c.R) / 4), (byte)(c.G + (255 - c.G) / 4), (byte)(c.B + (255 - c.B) / 4));
        b.Background = new LinearGradientBrush(light, c, 45);
    }

    /// <summary>Dresses a row of tiles for the current theme: tiles with no art take the theme's poster colours in
    /// turn, and themes with coloured frames (TileFrames) give each tile the next frame colour.</summary>
    private void Recolour(Panel tiles)
    {
        var posters = TryFindResource("PosterColours") as Color[] ?? [Color.FromRgb(0x3D, 0x6B, 0xF5)];
        var frames = TryFindResource("TileFrames") as Color[];
        int i = 0, p = 0;
        foreach (var b in tiles.Children.OfType<Button>())
        {
            var caption = b.Content is StackPanel { Children.Count: > 1 } plate ? plate.Children[1] as TextBlock : null;
            if (frames is { Length: > 0 })
            {
                var frame = new SolidColorBrush(frames[i++ % frames.Length]);
                b.BorderBrush = frame;
                if (frames.Length > 1 && caption is not null && caption.Tag is not "accent") caption.Foreground = frame;
            }
            else
            {
                b.ClearValue(BorderBrushProperty);
                caption?.SetResourceReference(TextBlock.ForegroundProperty, caption.Tag is "accent" ? "Accent" : "Muted");
            }
            if (b.Background is not ImageBrush)
            {
                var c = posters[p++ % posters.Length];
                var light = Color.FromRgb((byte)(c.R + (255 - c.R) / 4), (byte)(c.G + (255 - c.G) / 4), (byte)(c.B + (255 - c.B) / 4));
                b.Background = new LinearGradientBrush(light, c, 45);
            }
        }
    }

    /// <summary>A new look was picked: redraw what code draws (backdrop, tile colours, ticker). Everything
    /// declared in XAML follows the new theme by itself.</summary>
    private void OnThemeChanged()
    {
        DrawBackdrop();
        Recolour(HomeTiles); Recolour(CatalogueTiles); Recolour(SearchResults); RecolourShelves();
        RedrawFamily();   // family cards set a few colours in code: rebuild them in the new look
        if (_state?.Rules is { } rules) { SetTicker(rules.Kid.Name); ShowFuel(rules.Time); }
        if (ThemeOverlay.Visibility == Visibility.Visible) BuildThemeChoices();
    }

    /// <summary>The time left as a bar: green, then amber, then red.</summary>
    private void ShowFuel(TimeState t)
    {
        var total = Math.Max(1, t.Allowance + t.Granted);
        var left = Math.Clamp((double)t.MinutesLeft / total, 0, 1);
        FuelFill.Width = Math.Round(FuelLane.Width * left);
        var fuel = t.Warn || left <= 0.12 ? "FuelEmpty" : left <= 0.34 ? "FuelLow" : "FuelOk";
        FuelFill.SetResourceReference(Border.BackgroundProperty, fuel);
        _bar?.SetTime(TimeLeft.Text, fuel);
    }

    // ------------------------------------------------------------------ actions

    /// <summary>Windows won't let a background window steal focus with Activate() alone; a brief Topmost does it.</summary>
    private void BringToFront()
    {
        var wasTop = Topmost;
        Topmost = true;
        Activate();
        Topmost = wasTop;
    }

    private void DismissMessage(object s, RoutedEventArgs e) => ForgetMessage(_shownMessage);

    private void ForgetMessage(int id)
    {
        if (id >= 0) _dismissed.Add(id);
        if (id == _shownMessage) MessageBanner.Visibility = LockMessage.Visibility = Visibility.Collapsed;
    }

    private static string? SafeInFront()
    {
        try { return StrayWindows.InFront(); }
        catch { return null; }
    }

    private void ShowHome(object s, RoutedEventArgs e) { HomeTiles.Visibility = Visibility.Visible; CataloguePanel.Visibility = Visibility.Collapsed; NavHome.Tag = "on"; NavMore.Tag = null; ShowFamilyPanel(); }
    private void ShowCatalogue(object s, RoutedEventArgs e)
    {
        HomeTiles.Visibility = Visibility.Collapsed; CataloguePanel.Visibility = Visibility.Visible; NavHome.Tag = null; NavMore.Tag = "on"; FamilyPanel.Visibility = Visibility.Collapsed;
        _ = LoadDiscoverAsync();
    }

    private async Task InstallAsync(Game g)
    {
        try
        {
            var r = await _helper.GetAsync<InstallResult>(new PipeRequest("install", GameId: g.Id));
            switch (r?.Action)
            {
                case "uri": if (!Launcher.OpenUri(r.Uri!, g.Title)) return; break;      // it has already said why not
                case "exec": Process.Start(new ProcessStartInfo(r.Uri!, r.Args ?? "") { UseShellExecute = false }); break;
            }
            StatusLine.Text = r?.Message ?? "";
        }
        catch (HelperSaidNo no) { StatusLine.Text = no.Message; }
        catch (Exception ex) { CouldNotStart(g.Title, ex); }
    }

    /// <summary>A program for the kid is missing or would not start: he gets a plain sentence on his screen and
    /// his parents get a line in his activity feed. Windows' own error text never reaches him.</summary>
    private void CouldNotStart(string what, Exception ex)
    {
        StatusLine.Text = $"{what} couldn't start on this PC. A parent has been told.";
        // Plain words for the parents' alert; Windows' own text ("An error occurred trying to start process ...") stays out.
        var code = ex is System.ComponentModel.Win32Exception w ? w.NativeErrorCode : ex.HResult;
        _ = TellParentsAsync(ex is System.IO.FileNotFoundException
            ? $"{what} isn't on the PC."
            : $"{what} didn't open when {_state?.Rules?.Kid.Name ?? "he"} pressed it (Windows code 0x{code:X8}). Pressing it again usually works.");
    }

    private async Task TellParentsAsync(string detail)
    {
        try { await _helper.GetAsync<object>(new PipeRequest("problem", Detail: detail)); }
        catch { /* the helper is restarting; the kid already has his answer */ }
    }

    /// <summary>What to show the kid when something failed: the helper's own sentence if it gave one, otherwise nothing technical.</summary>
    internal static string Plain(Exception ex) => ex is HelperSaidNo ? ex.Message : "Try again in a minute.";

    private async void AskForGame(object s, RoutedEventArgs e)
    {
        var title = AskGameBox.Text.Trim();
        if (title.Length == 0) return;
        SearchHead.Visibility = Visibility.Visible;
        await SendRequest("game", title, $"Sent! Mom or Dad will look at \"{title}\".", SearchStatus);
        if (SearchStatus.Text.StartsWith("Sent")) { _askedThisSession.Add(title); _justAsked[title] = DateTimeOffset.Now; if (_state?.Rules is { } rules) BuildAsked(rules); }
        AskGameBox.Clear();
    }

    private async void AskForTime(object s, RoutedEventArgs e) =>
        await SendRequest("time", (string)((Button)s).Tag, "Sent! Waiting for Mom or Dad.", LockStatus);

    private async void AskForTimeHome(object s, RoutedEventArgs e) =>
        await SendRequest("time", "15", "Asked for 15 more minutes. Waiting for Mom or Dad.");

    private async void SearchKeyDown(object s, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; await SearchGamesAsync(); }
    }

    private async void SearchGames(object s, RoutedEventArgs e) => await SearchGamesAsync();

    private async Task SearchGamesAsync()
    {
        var q = AskGameBox.Text.Trim();
        if (q.Length < 2) return;
        SearchStatus.Text = "Searching…";
        SearchHead.Visibility = Visibility.Visible;
        SearchResults.Children.Clear();
        try
        {
            var hits = await _helper.GetAsync<List<GameHit>>(new PipeRequest("game_search", Detail: q)) ?? [];
            Game? His(GameHit h) => h.GameId is { } id ? _state?.Rules?.Games.FirstOrDefault(x => x.Id == id) : null;
            var have = hits.Count(h => His(h) is not null);
            SearchStatus.Text = hits.Count == 0 ? $"Nothing found for \"{q}\". You can still ask for it by name."
                : have == hits.Count ? $"Games called \"{q}\". {(have == 1 ? "This one is" : "These are")} yours already."
                : $"Games called \"{q}\". Tap one to ask Mom or Dad for it{(have > 0 ? ", or to play one you have" : "")}.";
            foreach (var g in hits)
            {
                if (His(g) is { } his) { SearchResults.Children.Add(HisGameTile(g, his)); continue; }
                var asked = AlreadyAsked(g.Name);
                var facts = asked ? "Asked, waiting" : HitFacts(g);
                SearchResults.Children.Add(Tile(facts.Length == 0 ? g.Name : $"{g.Name}\n{facts}", () => ShowAsk(g), enabled: !asked, image: g.ImageUrl, small: true));
            }
            Recolour(SearchResults);
        }
        catch (Exception ex) { SearchStatus.Text = $"Search isn't working right now. {Plain(ex)}"; }
    }

    private bool AlreadyAsked(string title) =>
        _state?.Rules?.PendingRequests.Any(r => r.Kind == "game" && r.Detail.Equals(title, StringComparison.OrdinalIgnoreCase)) == true
        || _askedThisSession.Contains(title);

    private readonly HashSet<string> _askedThisSession = new(StringComparer.OrdinalIgnoreCase);
    private GameHit? _asking;

    private void ShowAsk(GameHit g)
    {
        _asking = g;
        AskTitle.Text = g.Name;
        AskRating.Text = (string.IsNullOrEmpty(g.Esrb) ? "No rating listed" : $"Rated {g.Esrb}") + (string.IsNullOrEmpty(g.Store) ? "" : $" · {g.Store}");
        AskBlurb.Text = System.Net.WebUtility.HtmlDecode(g.Description ?? "");
        AskArt.ImageSource = LoadArt(g.ImageUrl);
        AskNote.Text = AskStatus.Text = "";
        AskSend.IsEnabled = AskPay.IsEnabled = true;
        // Chore points: the price, and a second button when he has enough (held points for other games don't count).
        var p = g.Points;
        AskPointsBox.Visibility = p is null ? Visibility.Collapsed : Visibility.Visible;
        AskPay.Visibility = p is { CanPay: true } ? Visibility.Visible : Visibility.Collapsed;
        if (p is not null)
        {
            AskPay.Content = $"Use my {p.Points} points";
            AskPointsText.Text = p.CanPay
                ? $"Costs {p.Points} points ({p.Price}). Use your points and Mom or Dad buy it for you. Your points only come off when they do."
                : $"Costs {p.Points} points ({p.Price}). {(string.IsNullOrEmpty(p.Why) ? "Your points aren't showing right now." : p.Why)} You can still ask for it.";
        }
        AskOverlay.Visibility = Visibility.Visible;
        AskNote.Focus();
    }

    private void CancelAsk(object s, RoutedEventArgs e) { AskOverlay.Visibility = Visibility.Collapsed; _asking = null; }

    private void ConfirmAsk(object s, RoutedEventArgs e) => _ = SendAskAsync(withPoints: false);

    private void ConfirmAskWithPoints(object s, RoutedEventArgs e) => _ = SendAskAsync(withPoints: true);

    private async Task SendAskAsync(bool withPoints)
    {
        if (_asking is not { } g) return;
        AskSend.IsEnabled = AskPay.IsEnabled = false;
        AskStatus.Text = "Sending…";
        try
        {
            var pts = withPoints ? g.Points?.Points : null;
            await _helper.GetAsync<object>(new PipeRequest("request", Kind: "game", Detail: g.Name, Note: AskNote.Text.Trim(), Ref: g.Ref, Points: pts));
            _askedThisSession.Add(g.Name);
            _justAsked[g.Name] = DateTimeOffset.Now;
            AskOverlay.Visibility = Visibility.Collapsed;
            BuildShelves();   // redraw so the tile shows "Asked, waiting"
            if (_state?.Rules is { } rules) BuildAsked(rules);
            if (AskGameBox.Text.Trim().Length >= 2) await SearchGamesAsync();
            SearchHead.Visibility = Visibility.Visible;
            SearchStatus.Text = pts is { } used
                ? $"Sent! You offered {used} points for \"{g.Name}\". They come off when Mom or Dad buy it, and stay yours if they don't."
                : $"Sent! Mom or Dad will look at \"{g.Name}\". If they say yes, it shows up under Ready for you.";
            _ = LoadDiscoverAsync(force: true);
            if (pts is not null) await RefreshAsync();   // the points card shows what he has left to spend
        }
        catch (Exception ex)
        {
            AskStatus.Text = $"Couldn't send. {Plain(ex)}";
            AskSend.IsEnabled = AskPay.IsEnabled = true;
        }
    }

    private async Task SendRequest(string kind, string detail, string okText, TextBlock? target = null, string? reference = null)
    {
        target ??= StatusLine;
        try
        {
            await _helper.GetAsync<object>(new PipeRequest("request", Kind: kind, Detail: detail, Ref: reference));
            target.Text = okText;
        }
        catch (Exception ex) { target.Text = $"Couldn't send. {Plain(ex)}"; }
    }

    private string _voiceRoom = "", _voiceRoomName = "";   // "family" or "friends", and the hub's name for the room

    /// <summary>Opens the voice window for a call: his own room, the family room, or his brother's when the friend they
    /// share is already in there. Only one at a time, so switching rooms leaves the other one.</summary>
    /// <param name="calling">Who is being rung, for the window to say so ("" when they are already there).</param>
    /// <param name="behind">He answered from inside a game: the window opens behind it and he keeps playing.</param>
    private async Task OpenVoiceAsync(bool family, long call = 0, string calling = "", bool behind = false)
    {
        var room = family ? "family" : "friends";
        try
        {
            var vt = await _helper.GetAsync<VoiceToken>(new PipeRequest("voice_token", Detail: call.ToString()));
            if (_voice is { IsLoaded: true })
            {
                if (_voiceRoomName == vt!.Room)   // one more person rung into the call he is already in
                {
                    _voice.Calling(calling);
                    if (behind) return;
                    if (_voice.WindowState == WindowState.Minimized) _voice.WindowState = WindowState.Normal;
                    _voice.Activate();
                    return;
                }
                _voice.Close();
            }
            // No Owner: an owned window always sits above the home screen, so it would float over everything again.
            var w = new VoiceWindow(vt!, _state!.Rules!.Kid.Name, Theme.Current, family, calling, behind);
            w.Closed += async (_, _) =>
            {
                if (_voice != w) return;
                _voice = null; _voiceRoom = _voiceRoomName = "";
                HangUpRinging();
                RedrawFamily();
                try { await _helper.GetAsync<object>(new PipeRequest("voice_state", Detail: "")); } catch { /* helper restarting */ }
            };
            _voice = w; _voiceRoom = room; _voiceRoomName = vt!.Room;
            w.Show();
            RedrawFamily();   // the Talk button turns into "You're in family voice" straight away
            try { await _helper.GetAsync<object>(new PipeRequest("voice_state", Detail: room)); } catch { /* only feeds the Family row */ }
        }
        catch (HelperSaidNo no) { CallSays(no.Message); HangUpRinging(); }      // "Voice chat is off while the PC is locked."
        catch (Exception ex) { CouldNotStart("Voice chat", ex); HangUpRinging(); }
    }

    private void ShutDown(object s, RoutedEventArgs e)
    {
        if (App.DemoScene is not null) return;
        Shutdown("/s /t 0");
    }
}
