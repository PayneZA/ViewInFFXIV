using System.Text.Json.Serialization;

namespace ViewInFFXIV.Shared;

public sealed class HostCommand
{
    [JsonPropertyName("op")]
    public string Op { get; set; } = "";

    [JsonPropertyName("arg")]
    public string? Arg { get; set; }

    [JsonPropertyName("arg2")]
    public string? Arg2 { get; set; }

    [JsonPropertyName("arg3")]
    public string? Arg3 { get; set; }

    [JsonPropertyName("arg4")]
    public string? Arg4 { get; set; }

    [JsonPropertyName("arg5")]
    public string? Arg5 { get; set; }

    public static HostCommand Ping() => new() { Op = "ping" };

    public static HostCommand Quit() => new() { Op = "quit" };

    public static HostCommand Managed(string op, string? arg = null, string? arg2 = null, string? arg3 = null, string? arg4 = null, string? arg5 = null) =>
        new() { Op = op, Arg = arg, Arg2 = arg2, Arg3 = arg3, Arg4 = arg4, Arg5 = arg5 };
}

/// <summary>Watch-party commands: the helper launches and drives its own off-screen browser.</summary>
public static class ManagedOps
{
    /// <summary>
    /// Arg = browser profile folder, Arg2 = the game's GPU adapter LUID (decimal), Arg3 = browser id
    /// (<see cref="Browsers"/>; a different browser than the running one replaces it), Arg4 = profile folder for the
    /// browser that plays the party's video.
    /// </summary>
    public const string Start = "ffStart";
    public const string Stop = "ffStop";
    public const string Create = "ffCreate";
    /// <summary>Arg = w2g link, Arg2 = optional nickname (typed into w2g's guest welcome screen).</summary>
    public const string Join = "ffJoin";
    public const string Name = "ffName";
    public const string Play = "ffPlay";
    /// <summary>Pops a browser out onto your monitor; Arg = <see cref="StreamTarget"/> for the stream browser, else the party's.</summary>
    public const string Show = "ffShow";

    /// <summary>Pops it back in (off-screen, still on the TV); Arg as for <see cref="Show"/>.</summary>
    public const string Hide = "ffHide";

    /// <summary>
    /// Puts a Twitch channel on the TV in a second browser with its own profile; the party keeps running, muted.
    /// Arg = channel, Arg2 = profile folder, Arg3 = browser id, Arg4 = the game's GPU adapter LUID (decimal).
    /// </summary>
    public const string Twitch = "ffTwitch";

    /// <summary>
    /// Puts the video on any web page on the TV, in the stream browser with its own profile; the party keeps running,
    /// muted. Arg = the page's link, Arg2 = profile folder, Arg3 = browser id, Arg4 = the game's GPU adapter LUID
    /// (decimal), Arg5 = who watches it: empty for you only, <see cref="LinkShare"/> to watch it together with the
    /// party, or <see cref="LinkJoin"/> + a session id to join what a friend shares.
    /// </summary>
    public const string Link = "ffLink";

    public const string LinkShare = "share";

    public const string LinkJoin = "join:";

    /// <summary>
    /// Watching links together with the party. Arg = <see cref="SyncRelay"/> (Arg2 = the relay's address, empty to
    /// stay off it; Arg3 = your name, shown to friends when you share), <see cref="SyncShare"/> (shares the link on
    /// your TV now), or <see cref="SyncRoom"/> (developer helpers only: Arg2 = a room to use without a party).
    /// </summary>
    public const string Sync = "ffSync";

    public const string SyncRelay = "relay";

    public const string SyncShare = "share";

    public const string SyncRoom = "room";

    /// <summary>
    /// Plays, pauses or seeks the video link: Arg = "play", "pause", <see cref="PlaybackCommands.Toggle"/>, or
    /// <see cref="PlaybackCommands.Seek"/> / <see cref="PlaybackCommands.Skip"/>.
    /// </summary>
    public const string StreamControl = "ffStreamControl";

    /// <summary>Closes the stream browser; the TV goes back to the party.</summary>
    public const string StreamStop = "ffStreamStop";

    public const string StreamTarget = "stream";

    /// <summary>
    /// Mirrors one of your windows on the TV, fitted with its aspect ratio kept; ends Twitch, the party keeps running,
    /// muted. A minimised window is shown again. Arg = window handle (decimal), Arg3 = the game's window handle
    /// (decimal), Arg4 = the game's GPU adapter LUID (decimal).
    /// </summary>
    public const string Window = "ffWindow";

    /// <summary>
    /// Fixes for the shared window: Arg = <see cref="WindowShow"/>, <see cref="WindowBigger"/> or
    /// <see cref="WindowMove"/>.
    /// </summary>
    public const string WindowAct = "ffWindowAct";

    /// <summary>Shows a minimised window again, without taking the focus.</summary>
    public const string WindowShow = "show";

    /// <summary>Makes it fill its monitor (behind the game, if it is on the game's monitor).</summary>
    public const string WindowBigger = "bigger";

    /// <summary>Moves it to a monitor the game isn't on, filling it.</summary>
    public const string WindowMove = "move";

    /// <summary>Takes the window off the TV; the TV goes back to the party.</summary>
    public const string WindowStop = "ffWindowStop";

    /// <summary>Playback control; see <see cref="PlaybackCommands"/> for the argument format.</summary>
    public const string Control = "ffControl";

    /// <summary>Spatial audio: Arg = gain 0..1, Arg2 = pan -1..1 (invariant culture), applied on top of the volume.</summary>
    public const string Audio = "ffAudio";

    /// <summary>
    /// Empties the browser cache, running browsers included; sign-ins stay. Arg = the plugin's configuration folder,
    /// Arg2 = <see cref="CacheParty"/> or <see cref="CacheAll"/>, Arg3 = a request id that comes back in
    /// <see cref="HostStatus.CacheClear"/> when it is done.
    /// </summary>
    public const string ClearCache = "ffClearCache";

    public const string CacheParty = "party";

    public const string CacheAll = "all";

    public static bool IsManaged(string op) => op.StartsWith("ff", StringComparison.Ordinal);
}

/// <summary>Arguments for <see cref="ManagedOps.Control"/>.</summary>
public static class PlaybackCommands
{
    public const string Toggle = "toggle";

    public static string Seek(double seconds) => $"seek:{seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    public static string Skip(double seconds) => $"skip:{seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    public static string Volume(int percent) => $"volume:{percent}";

    /// <summary>English subtitles on (English track, else auto-generated English, else auto-translated) or off.</summary>
    public static string Subtitles(bool on) => on ? "cc:on" : "cc:off";
}
