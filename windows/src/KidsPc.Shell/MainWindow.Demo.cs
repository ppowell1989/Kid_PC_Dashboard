using System.Windows;

namespace KidsPc.Shell;

/// <summary>Walks the window to the screen a demo scene asks for (see Demo.cs).</summary>
public partial class MainWindow
{
    private async Task ShowDemoSceneAsync(string scene)
    {
        switch (scene)
        {
            case "catalogue":   // shelves to browse, nothing typed
            case "art-catalogue":
                ShowCatalogue(this, new RoutedEventArgs());
                await LoadDiscoverAsync(force: true);
                break;
            case "search":
            case "ask":
            case "ask-short":
                ShowCatalogue(this, new RoutedEventArgs());
                AskGameBox.Text = "space";
                await SearchGamesAsync();
                if (scene is "ask" or "ask-short")
                {
                    var hits = await _helper.GetAsync<List<KidsPc.Shared.GameHit>>(new KidsPc.Shared.PipeRequest("game_search", Detail: "space"));
                    ShowAsk(hits![2]);
                    AskNote.Text = "Barrett has it and we want to build rockets together";
                }
                break;
            case "chat":
                ToggleChat(this, new RoutedEventArgs());
                break;
            case "chat-friend":   // a friend's chat with a picture and a link in it
                await PollConvsAsync();
                _conv = "friend-demo";
                ToggleChat(this, new RoutedEventArgs());
                break;
            case "chat-group":    // a group a parent made: the brothers, two friends and Grandma
                await PollConvsAsync();
                _conv = "group-demo";
                ToggleChat(this, new RoutedEventArgs());
                break;
            case "chat-ask-group":   // he asks for a new group: some people picked, one ask already waiting
                await PollConvsAsync();
                ToggleChat(this, new RoutedEventArgs());
                await Task.Delay(300);
                ShowGroupAsk(["kid:barrett", "friend:b", "relative:d"], "Minecraft weekend");
                break;
            case "new-message":   // Max and Mom wrote while he was playing: their cards and "All chats" say so
                await PollConvsAsync();
                _chatSeen["friend-demo"] = _chatSeen["family"] = 0;
                UpdateBadge();
                break;
            case "asked":   // "Ask for more time" pressed over and over: one ask goes out, and the button says so
                for (var i = 0; i < 5; i++) AskTimeButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                break;
            case "power":
                OpenPower(this, new RoutedEventArgs());
                break;
            case "stuck":    // Ctrl+Shift+Esc with a frozen game
                ShowStuck((IntPtr)102);
                break;
            case "sound":    // the bar's Sound list
                _bar?.ShowSound();
                break;
            case "stores":   // the bar's list of game stores, open
                _bar?.ShowStores();
                break;
            case var tour when tour.StartsWith("tour-"):   // one step, or "tour-plain" = outside Christmas ("tour" opens by itself, see MaybeStartTour)
                await Task.Delay(1500);                   // game art in place, so the tiles have their final size
                StartTour(christmas: scene != "tour-plain", at: scene[5..]);
                break;
            case "site-ask":    // Chrome wouldn't open a website: the card that lets him ask for it
                ShowSiteAsk("scratch.mit.edu");
                break;
            case "site-open":   // ...and the one when a parent said yes
                SiteCard.Opened("scratch.mit.edu", () => { });
                break;
            case "themes":
                OpenThemes(this, new RoutedEventArgs());
                break;
            case "voice":
                await OpenVoiceAsync(family: false);   // voice.html shows a made-up room when the token says "demo"
                break;
            case "calling":   // his own call, ringing
                await OpenVoiceAsync(family: false, calling: "Max");
                break;
            case "friends":   // who to call or write to
                await PollCallsAsync();
                OpenFriends();
                break;
            case "call":      // a friend is calling
                await PollCallsAsync();
                break;
            case "family":
                await OpenVoiceAsync(family: true);   // Barrett is "in family voice" on the card behind it
                break;
        }
    }
}
