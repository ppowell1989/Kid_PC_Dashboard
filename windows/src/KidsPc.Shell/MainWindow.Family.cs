using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using KidsPc.Shared;

namespace KidsPc.Shell;

/// <summary>
/// The "Friends and family" row at the top of the home screen, and the one place to reach anybody: his brother with what
/// he is playing and a one-tap Join, each friend with Message and Call, and Mom and Dad (the family chat). "All chats"
/// next to the heading opens the chat panel, group chats included. The boys sit next to each other, so a brother has no
/// Talk button unless a parent turns calls between the kids on.
/// The row never wraps: friends who don't fit are behind a last card that opens the whole list.
/// Colours and shapes come from the theme by resource name, so the row follows whichever look is picked.
/// </summary>
public partial class MainWindow
{
    private string _familySig = "";

    private void ShowFamilyPanel() =>
        FamilyPanel.Visibility = FamilyCards.Children.Count > 0 && CataloguePanel.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;

    private void RedrawFamily()
    {
        _familySig = "";
        if (_state?.Rules is { } r) BuildFamily(r);
    }

    private const double PersonWidth = 338, PersonGap = 22;   // the game tiles' own width, so the cards line up with them

    /// <summary>How many cards fit side by side (the row's padding and the scroll bar taken off).</summary>
    private int PeopleThatFit() => Math.Max(2, (int)((HomeScroll.ActualWidth - 40 - 10 + PersonGap) / (PersonWidth + PersonGap)));

    private void BuildFamily(Rules rules)
    {
        var family = rules.Family ?? [];
        var friends = FriendsNow(rules);
        var installed = _state!.InstalledGameIds;
        var parents = _convs.FirstOrDefault(c => c.Kind == "family");
        var fit = PeopleThatFit();
        // Friends take what his brothers, Mom and Dad leave free. When not all of them fit, the last place is for the rest.
        var room = Math.Max(1, fit - family.Count - (parents is null ? 0 : 1));
        var shown = friends.Count <= room ? friends : friends.Take(room - 1).ToList();
        ChatConv? Conv(string id) => _convs.FirstOrDefault(c => c.Id == id);
        bool New(string id) => Conv(id) is { } c && Unread(c);

        var sig = string.Join("|", family.Select(f => $"{f.Id}:{f.Online}:{f.Running}:{f.Locked}:{f.InFamilyVoice}:{f.JoinGame?.Id}:{f.AskRef}:{(f.JoinGame is { } g && installed.Contains(g.Id))}:{AlreadyAsked(f.GameTitle)}"))
                  + $"|voice:{rules.FamilyVoice}:{_voiceRoom}|fit:{fit}|friends:{friends.Count}:"
                  + string.Join("|", shown.Select(f => $"{f.Id}:{f.Name}:{f.State}:{f.With}:{Conv(f.Id) is not null}:{New(f.Id)}"))
                  + $"|parents:{parents is not null && Unread(parents)}:{parents is null}";
        if (sig == _familySig) return;
        _familySig = sig;
        FamilyCards.Children.Clear();
        foreach (var f in family) FamilyCards.Children.Add(BrotherCard(f, rules, installed));
        foreach (var f in shown) FamilyCards.Children.Add(FriendCard(f, Conv(f.Id) is not null, New(f.Id)));
        if (shown.Count < friends.Count)
        {
            var more = friends.Count - shown.Count;
            FamilyCards.Children.Add(PersonCard("friend", shown.Count == 0 ? "Friends" : $"{more} more friend{(more == 1 ? "" : "s")}", "Call or message", null, "\uE716", ActionButton("See all", OpenFriends, quiet: true)));
        }
        if (parents is not null)
            FamilyCards.Children.Add(PersonCard("parents", "Mom and Dad", "Family chat", null, "\uE716", MessageButton("family", Unread(parents))));
        ShowFamilyPanel();
    }

    private UIElement FriendCard(FriendAround f, bool canWrite, bool unread)
    {
        var (words, around) = FriendWords(f);
        var call = ActionButton(f.State == "talking" ? "Join" : "Call", () => _ = CallAsync(f.Id), quiet: unread);
        return canWrite
            ? PersonCard("friend", f.Name, f.State == "away" ? "Not around right now" : words, around, null, call, MessageButton(f.Id, unread))
            : PersonCard("friend", f.Name, words, around, null, call);
    }

    /// <summary>Opens that chat. Blue and "New message" while there is one he hasn't read.</summary>
    private Button MessageButton(string conv, bool unread) => ActionButton(unread ? "New message" : "Message", async () => await OpenChatAsync(conv), quiet: !unread);

    private UIElement BrotherCard(FamilyMember f, Rules rules, List<int> installed)
    {
        var doing = f.InFamilyVoice ? "In family voice"
            : !f.Online ? "PC is off"
            : f.Locked ? "Done for today"
            : f.Running == "Chrome" ? "On the web"
            : f.Running.Length > 0 ? $"Playing {f.Running}"
            : "On the home screen";

        // What he can do: join the game, get it or ask for it. The line above the button names the game.
        var actions = new List<Button>();
        if (f.JoinGame is { } g)
        {
            var join = installed.Contains(g.Id)
                ? ActionButton("Join game", () => JoinGame(f, g))
                : ActionButton("Get this game", async () => await InstallAsync(g));
            join.ToolTip = g.Title;
            actions.Add(join);
        }
        else if (f.GameTitle.Length > 0 && f.AskRef.Length > 0 && !f.Locked)
        {
            var asked = AlreadyAsked(f.GameTitle);
            var ask = ActionButton(asked ? "Asked, waiting" : "Ask to play it", async () =>
            {
                _askedThisSession.Add(f.GameTitle);
                await SendRequest("game", f.GameTitle, $"Sent! Mom or Dad will look at \"{f.GameTitle}\".", reference: f.AskRef);
                RedrawFamily();
            }, enabled: !asked);
            ask.ToolTip = f.GameTitle;
            actions.Add(ask);
        }
        if (rules.FamilyVoice)
        {
            var inRoom = _voiceRoom == "family";
            actions.Add(ActionButton(inRoom ? "Talking" : f.InFamilyVoice ? "Join call" : "Talk", async () => await CallAsync($"kid:{f.Id}"),
                quiet: actions.Count > 0, enabled: !inRoom));
        }
        return PersonCard("brother", f.Name, doing, f.Online && !f.Locked, null, [.. actions]);
    }

    /// <param name="who">"brother", "friend" or "parents": the welcome tour finds its cards by this.</param>
    /// <param name="around">The dot on the picture: green, grey, or none.</param>
    /// <param name="glyph">An icon in the circle instead of the first letter of the name.</param>
    private static FrameworkElement PersonCard(string who, string name, string words, bool? around, string? glyph, params Button[] actions)
    {
        var orb = new Grid { Width = 52, Height = 52, Margin = new Thickness(0, 0, 14, 0) };
        var circle = new Ellipse();
        circle.SetResourceReference(Shape.FillProperty, "AccentSoft");
        orb.Children.Add(circle);
        var initial = new TextBlock { Text = glyph ?? name[..1].ToUpperInvariant(), FontSize = glyph is null ? 25 : 22, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        initial.SetResourceReference(TextBlock.FontFamilyProperty, glyph is null ? "Display" : "Icons");
        initial.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        orb.Children.Add(initial);
        if (around is { } on)
        {
            var dot = new Ellipse { Width = 16, Height = 16, StrokeThickness = 3, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
            dot.SetResourceReference(Shape.FillProperty, on ? "Good" : "Thumb");
            dot.SetResourceReference(Shape.StrokeProperty, "Card");
            orb.Children.Add(dot);
        }

        var title = new TextBlock { Text = name, FontSize = 22, TextTrimming = TextTrimming.CharacterEllipsis };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "Display");
        var status = new TextBlock { Text = words, FontSize = 16, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = words };
        status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        DockPanel.SetDock(orb, Dock.Left);
        var head = new DockPanel { Children = { orb, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { title, status } } } };

        var body = new StackPanel { Children = { head } };
        if (actions.Length > 0)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
            foreach (var b in actions) { b.Margin = new Thickness(0, 0, 8, 0); row.Children.Add(b); }
            body.Children.Add(row);
        }

        var card = new Grid { Width = PersonWidth, Margin = new Thickness(0, 0, PersonGap, 0), Tag = who };
        var shadow = new Border();
        shadow.SetResourceReference(StyleProperty, "Shadow");
        var box = new Border { Padding = new Thickness(18, 16, 12, 18), Child = body };
        box.SetResourceReference(StyleProperty, "CardBox");
        card.Children.Add(shadow);
        card.Children.Add(box);
        return card;
    }

    private static Button ActionButton(string text, Action onClick, bool quiet = false, bool enabled = true)
    {
        var b = new Button { Content = text, IsEnabled = enabled, Margin = new Thickness(0, 0, 10, 8) };
        b.SetResourceReference(StyleProperty, "Pill");
        if (quiet)
        {
            b.SetResourceReference(BackgroundProperty, "Card");
            b.SetResourceReference(ForegroundProperty, "Text");
            b.SetResourceReference(BorderBrushProperty, "Line");
        }
        b.Click += (_, _) => onClick();
        return b;
    }

    /// <summary>Starts the same game his brother is in. Getting into the same match is then up to the game
    /// itself (Steam friends, a party code); the shell gets both of them into the game.</summary>
    private void JoinGame(FamilyMember f, Game g)
    {
        if (Launcher.LaunchGame(g))
            StatusLine.Text = $"Starting {g.Title}. {f.Name} is already in there!";
    }
}
