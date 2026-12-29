using System.Text.Json;
using System.Text.Json.Serialization;

namespace KidsPc.Shared;

// Mirrors the hub's /api/device/rules response (hub/app/main.py).

public sealed record KidInfo(string Id, string Name);

public sealed record TimeState(
    int Allowance, int Granted, int Used,
    [property: JsonPropertyName("minutes_left")] int MinutesLeft,
    [property: JsonPropertyName("minutes_to_bedtime")] int MinutesToBedtime,
    bool Locked,
    [property: JsonPropertyName("lock_reason")] string LockReason,   // "", time, bedtime, outside_hours, paused
    bool Warn,
    [property: JsonPropertyName("minutes_to_stop")] int MinutesToStop = 0,   // until the play window ends or bedtime
    [property: JsonPropertyName("next_play")] string? NextPlay = null);      // ISO local time the next play window opens

public sealed record Game(
    int Id, string Title, string Launcher,
    [property: JsonPropertyName("launch_ref")] string LaunchRef,
    string Rating,
    [property: JsonPropertyName("image_url")] string ImageUrl,
    [property: JsonPropertyName("last_played")] string? LastPlayed = null,   // ISO time he last played it, "" = never
    bool New = false,                                                      // approved lately and not played yet
    string Together = "");                                                 // "online" (each from his own PC), "same_screen", or ""

public sealed record WebRules(string Mode, [property: JsonPropertyName("allowed_sites")] List<string> AllowedSites, DnsRules? Dns = null, SearchRules? Search = null);

/// <summary>Chrome's default search engine plus URL patterns that force searches through it.</summary>
public sealed record SearchRules(string Name, string Url, List<string> Block, List<string> Allow);

/// <summary>servers=[] leaves the PC's DNS alone; doh="" turns Chrome's secure DNS off.</summary>
public sealed record DnsRules(string Filter, List<string> Servers, string Doh);

/// <summary>The pipe's "site_state": whether the rules keep this website shut, and whether he has already asked for it.</summary>
public sealed record SiteState(bool Blocked, bool Asked);

public sealed record PendingRequest(int Id, string Kind, string Detail, string State,
    [property: JsonPropertyName("created_at")] string CreatedAt);

public sealed record Friend(string Code, [property: JsonPropertyName("friend_name")] string FriendName);

/// <summary>A brother, as the Family row shows him. JoinGame is set only when his game is approved for this kid too.</summary>
public sealed record FamilyMember(string Id, string Name, bool Online, string Running, bool Locked,
    [property: JsonPropertyName("in_family_voice")] bool InFamilyVoice,
    [property: JsonPropertyName("game_title")] string GameTitle,
    [property: JsonPropertyName("join_game")] Game? JoinGame,
    [property: JsonPropertyName("ask_ref")] string AskRef);

public sealed record Rules(
    KidInfo Kid,
    TimeState Time,
    [property: JsonPropertyName("warning_minutes")] int WarningMinutes,
    List<Game> Games,
    WebRules Web,
    [property: JsonPropertyName("game_pass_enabled")] bool GamePassEnabled,
    [property: JsonPropertyName("pending_requests")] List<PendingRequest> PendingRequests,
    List<Friend> Friends,
    [property: JsonPropertyName("managed_apps")] List<string>? ManagedApps = null,
    List<HubCommand>? Commands = null,
    List<FamilyMember>? Family = null,
    [property: JsonPropertyName("family_voice")] bool FamilyVoice = true,
    // A parent chose "install updates right away" for this PC: a new build goes in as soon as
    // no game or call has been open for five minutes, instead of waiting for the next restart or sign-in.
    [property: JsonPropertyName("auto_update")] bool AutoUpdate = false,
    // Approved games the hub wants on this PC: the helper installs them by itself, no tap from the kid.
    List<InstallItem>? Installs = null,
    // The family's time zone (IANA, e.g. "America/New_York"). The hub decides "today" and bedtime in it, and the
    // helper sets the PC's clock to match so the time on his screen agrees with when the PC locks.
    string? Timezone = null,
    // Skylight chore points he can spend on extra time; null when a parent hasn't linked Skylight for him.
    PointsOffer? Points = null,
    // Minutes a game keeps going after his time runs out mid-game, to finish the match or save (0: off).
    [property: JsonPropertyName("grace_minutes")] int GraceMinutes = 0,
    // "Finish my game" on the time warning keeps the game he is in open after his time runs out, until he leaves it or
    // this many minutes have gone by (0: no such button). See Overtime.cs.
    [property: JsonPropertyName("finish_minutes")] int FinishMinutes = 0,
    // A parent switched on troubleshooting access: the helper asks the hub for jobs (Troubleshooter.cs).
    bool Fix = false,
    // Games a parent asked to take off this PC (they stay approved). Retry is the round, as for installs.
    List<InstallItem>? Uninstalls = null,
    // Driver updates: on by default; a parent can pin the NVIDIA driver to hold (or roll back to) a known-good version.
    DriverRules? Drivers = null,
    // What may run in his account and whether the Steam store is shut on this PC. Null from an older hub: all on.
    Lockdown? Lockdown = null);

/// <summary>
/// The parents' lockdown switches for one kid. AppControl: only programs in folders an administrator installed to
/// may start in his account (Windows' own software restriction rules), and anything else that turns up is closed.
/// Allowed: programs or folders a parent let through anyway (full paths). SteamStore false: the Steam store
/// doesn't load on this PC (the library, installs and games still work). SteamCommunity false: the community pages don't
/// either, and without them nobody can be added as a Steam friend.
/// </summary>
public sealed record Lockdown(
    [property: JsonPropertyName("app_control")] bool AppControl = true,
    List<string>? Allowed = null,
    [property: JsonPropertyName("steam_store")] bool SteamStore = false,
    [property: JsonPropertyName("steam_community")] bool SteamCommunity = false,
    // The store is open until then, so a gift can be accepted (SteamGifts.cs), and closed again after it.
    [property: JsonPropertyName("steam_store_until")] DateTimeOffset? SteamStoreUntil = null)
{
    [JsonIgnore] public bool StoreOpenNow => SteamStore || SteamStoreUntil > DateTimeOffset.Now;
}

/// <summary>How the helper keeps drivers current. NvidiaPin "" = newest WHQL driver that has been out a week.</summary>
public sealed record DriverRules(bool Auto = true, [property: JsonPropertyName("nvidia_pin")] string NvidiaPin = "");

/// <summary>His Skylight points and the price of extra time. CanBuy false comes with Why, in his words.</summary>
public sealed record PointsOffer(int Balance,
    [property: JsonPropertyName("price_points")] int PricePoints,
    [property: JsonPropertyName("price_minutes")] int PriceMinutes,
    [property: JsonPropertyName("can_buy")] bool CanBuy,
    string Why = "",
    [property: JsonPropertyName("left_today")] int LeftToday = 0,
    int Held = 0);   // points he offered for games a parent hasn't answered yet (already taken off Balance)

public sealed record BoughtTime(int Minutes, int Points, int Balance);

/// <summary>One game on the PC's install list. Retry goes up each time a parent presses "Try again", and the helper starts that game over.
/// For a Steam game the hub also says whether the kid's Steam account owns it (null: it can't tell) and whether it is free:
/// a free game that isn't on the account yet won't download from a written manifest, so the PC opens Steam's Install box.</summary>
public sealed record InstallItem([property: JsonPropertyName("game_id")] int GameId, int Retry = 0, bool? Owned = null, bool Free = false);

/// <summary>Something the helper needs done in the kid's own session, where Steam and Battle.net run as him:
/// steam_start, steam_restart (so Steam reads a game it was just given), battlenet_install (Arg = product code),
/// epic_install (Arg = Epic app name: opens the Epic launcher's Install box for it), epic_start (opens it to be signed in),
/// minecraft_start (opens the Minecraft Launcher, to be signed in or to press Play there), minecraft_bedrock_store (opens
/// Minecraft for Windows' page in the Microsoft Store, to press Install),
/// steam_gift (restarts Steam on his screen: it shows waiting gifts when it starts),
/// steam_signin and battlenet_signin (a parent's Sign in button: the app in the foreground).
/// The shell carries out each Id once.</summary>
public sealed record Nudge(string Id, string Kind, string Arg = "");

/// <summary>A one-off action a parent sent from the dashboard.</summary>
public sealed record HubCommand(int Id, string Kind, string Arg, [property: JsonPropertyName("created_by")] string CreatedBy);

/// <summary>A message from a parent, shown on the kid's screen.</summary>
public sealed record ParentMessage(int Id, string From, string Text, DateTimeOffset At);

public sealed record VoiceToken(string Url, string Room, string Token);

/// <summary>What the hub says every two seconds about calls: who is ringing him, how his own calls are going, and which
/// friends are around. Ids of friends are their chat's id, never an invite link.</summary>
public sealed record CallNews(IncomingCall? Incoming, List<OutgoingCall> Outgoing, List<FriendAround> Friends);

/// <summary>Family = a brother is calling, to talk in the family voice room.</summary>
public sealed record IncomingCall(long Id, string Name, bool Family);

/// <summary>State: ringing, answered, declined or missed.</summary>
public sealed record OutgoingCall(long Id, string State, string Name);

/// <summary>State: here (on the chat page), alerts (page closed, but their phone or browser gets told), away, or talking
/// (With = the brother they are talking to; empty when they are in this kid's own room).</summary>
public sealed record FriendAround(string Id, string Name, string State, string With = "");

public sealed record CallStarted(long Id, string State, string Name, string Room);

/// <summary>What the helper hands the shell. Installed and Locked are decided on the PC by the helper
/// (Locked includes the offline fallback), so the shell just displays them.</summary>
public sealed record ShellState(Rules? Rules, List<int> InstalledGameIds, bool Locked, bool HubReachable, DateTimeOffset FetchedAt,
    List<ParentMessage>? Messages = null,
    List<Nudge>? Nudges = null,
    Dictionary<int, string>? Installing = null,    // game id -> a few words for its tile while it installs by itself, e.g. "Downloading 45%"
    Dictionary<int, int>? InstallPercent = null,   // game id -> how far its download is, for the bar on its tile (only when known)
    List<string>? SignInNeeded = null,            // stores (steam, battlenet, epic, minecraft) waiting for someone at the PC (sign in, or press Install): their windows stay on screen
    // Time ran out while he was in a game: it keeps going until this moment so he can finish (see Rules.GraceMinutes).
    DateTimeOffset? GraceUntil = null,
    bool InGame = false,                          // one of his games is running
    bool Finishing = false,                       // he pressed "Finish my game": GraceUntil is then the far end of it
    List<int>? GraceGames = null);                // the games that may go on until GraceUntil; nothing else starts

/// <summary>Reply to an install request: either the helper did it, or the shell should open a launcher URI.</summary>
public sealed record InstallResult(string Action, string? Uri, string Message, string? Args = null);

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
}

/// <summary>One chat message. Friend = an invited friend wrote it from the invite page. Picture = fetch it with
/// the "chat_picture_get" pipe op. Removed = a parent hid it (Text is then the hub's note saying so).</summary>
public sealed record ChatMessage(long Id, string Sender,
    [property: JsonPropertyName("kid_id")] string? KidId, string Text, string At, bool Mine,
    string Conv = "family", bool Friend = false, bool Picture = false, List<string>? Links = null, bool Removed = false,
    bool Video = false,    // a clip up to 30 s: Picture is its first frame; fetch the MP4 with "chat_video_get"
    bool Relative = false);   // a family member from outside the house (Grandma) wrote it from their link

/// <summary>A conversation the kid can open: the family chat, his brothers, one invited friend, or a group a parent
/// made (Kind "group"; People = everyone else in it: brothers, friends, family members, a parent).</summary>
public sealed record ChatConv(string Id, string Title, string Kind,
    [property: JsonPropertyName("last_id")] long LastId,
    [property: JsonPropertyName("last_other_id")] long LastOtherId,
    [property: JsonPropertyName("can_send")] bool CanSend, string Note = "", List<string>? People = null,
    [property: JsonPropertyName("last_from")] string LastFrom = "",     // who wrote the newest message from someone else, and what
    [property: JsonPropertyName("last_text")] string LastText = "");

public sealed record ChatList(List<ChatConv> Convs, bool Pictures, bool Links, bool Videos = false,
    [property: JsonPropertyName("group_people")] List<GroupPerson>? GroupPeople = null,
    [property: JsonPropertyName("group_asks")] List<GroupAsk>? GroupAsks = null);

/// <summary>Someone he may ask to have in a group chat. Ref is the hub's handle for them (never a friend's invite code).</summary>
public sealed record GroupPerson(string Ref, string Name, string Kind);

/// <summary>A group chat he asked for: State is pending, approved or declined.</summary>
public sealed record GroupAsk(long Id, string Name, string State, List<string>? People = null);

public sealed record ChatPicture(string Data);

/// <summary>A match from the hub's kid-safe game search (Steam, Battle.net, PC Game Pass). Ref names the game and
/// the store it would come from, "steam:620" or "battlenet:WoWC", and goes with his request to Mom or Dad.</summary>
public sealed record GameHit(string Ref, string Name,
    [property: JsonPropertyName("image_url")] string ImageUrl, string? Esrb = null, string? Description = null, string? Store = null,
    bool Asked = false,   // he already asked for it and a parent hasn't answered yet
    GamePoints? Points = null,   // what it costs in Skylight points; null when it can't be paid for with points
    [property: JsonPropertyName("game_id")] int? GameId = null);   // set when it is already one of his games (Rules.Games)

/// <summary>A game's price in Skylight chore points (100 points = $35 by default). CanPay is false when he doesn't have
/// enough, counting points already held for other games; Why says so in his words.</summary>
public sealed record GamePoints(int Points, string Price, [property: JsonPropertyName("can_pay")] bool CanPay, string Why = "");

/// <summary>"Get more games" shelves: games his brother has, then hand-picked ideas up to the rating a parent set.</summary>
public sealed record GameShelf(string Title, List<GameHit> Games);
public sealed record Discover(string Cap, List<GameShelf> Shelves);
