using System.Globalization;
using System.Runtime.InteropServices;
using ViewInFFXIV.Shared;

namespace ViewInFFXIV.Host;

/// <summary>
/// The video on any web page: paste a link and the helper opens it in the stream browser, with its own profile, and
/// shows only the video. While it runs, the TV shows it instead of the party (which keeps going, muted for you); the
/// link never goes to the party's room. It is yours only, unless you watch it together: then friends in the party with
/// Matinee get it on their TVs too, kept in step through Matinee's sync relay (encrypted with a key from the party's
/// invite). Pop out shows the page on your monitor, for anything the site wants you to click first, like an age check
/// or its play button.
/// </summary>
public sealed class LinkVideo
{
    private readonly Plugin plugin;
    private string? lastError;
    // The page last asked for, and the one whose "on the TV" notice was shown.
    private string wanted = "";
    private string announced = "";
    private bool stuckReported;
    private bool protectedReported;
    private bool bringToFront;
    private DateTime foregroundLockUntil = DateTime.MinValue;

    // Watching together: friends' shares already dealt with (opened, or offered once), the one you follow, and who
    // shares it; what the helper was last told about the relay.
    private readonly HashSet<string> handledOffers = [];
    private string followed = "";
    private string joiningBy = "";
    private string toldName = "";
    private string sharedNotice = "";
    private DateTime nextRelayTell = DateTime.MinValue;

    /// <summary>Matinee's sync relay (relay/ in the repository).</summary>
    public const string DefaultRelay = "https://matinee.naonao.dev";

    public LinkVideo(Plugin plugin)
    {
        this.plugin = plugin;
    }

    public StreamStatus Status => plugin.Host.Status.Stream;

    public bool Active => plugin.Host.HelperAlive && Status.Active && Status.Kind == StreamKinds.Link;

    /// <summary>A link was on the TV as of the last tick (to word a helper crash).</summary>
    public bool WasActive { get; private set; }

    /// <summary>Starting up or opening the page.</summary>
    public bool Starting => Active && Status.State == "starting";

    /// <summary>Has a video with a length to seek in (not live, not still loading).</summary>
    public bool CanSeek => Status.Picture && !Status.Live && Status.Duration > 0;

    public PartySyncStatus Sync => plugin.Host.Status.Sync;

    /// <summary>In a w2g party: the only time a link can be watched together.</summary>
    public bool InParty => plugin.HighPerformance.Active && plugin.HighPerformance.Status.RoomUrl.Length > 0;

    /// <summary>The relay to meet friends on, or empty when watching together is off.</summary>
    public string RelayAddress =>
        !plugin.Configuration.WatchTogether ? "" : plugin.Configuration.SyncRelay.Trim() is { Length: > 0 } own ? own : DefaultRelay;

    public bool CanShare => InParty && RelayAddress.Length > 0;

    /// <summary>The video on your TV is on your friends' TVs too.</summary>
    public bool Sharing => Active && Sync.Role == SyncRoles.Sharing;

    /// <summary>You watch what a friend shares.</summary>
    public bool Following => Active && Sync.Role == SyncRoles.Following;

    /// <summary>Who shares the video you follow.</summary>
    public string SharedBy => Sync.By.Length > 0 ? Sync.By : joiningBy.Length > 0 ? joiningBy : "a friend";

    /// <summary>A friend shares a video you aren't watching.</summary>
    public bool HasOffer => InParty && Sync.OfferSession.Length > 0 && Sync.OfferSession != Sync.Session;

    public string OfferBy => Sync.OfferBy.Length > 0 ? Sync.OfferBy : "A friend";

    /// <summary>The page's title, else the site.</summary>
    public string DisplayTitle => Status.Title.Length > 0 ? Status.Title : Status.Site.Length > 0 ? Status.Site : "Video link";

    /// <summary>Each browser keeps its own profile for links, apart from the party's and Twitch's.</summary>
    private static string ProfileDirectory(BrowserInfo browser) =>
        Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "Browser", "Link-" + (browser == Browsers.Brave ? "Brave" : browser == Browsers.Chrome ? "Chrome" : "Edge"));

    /// <summary>
    /// Puts the video on the linked page on the TV, for you only or (together) for everyone in the party. A Twitch link
    /// goes to Twitch, a w2g invite joins it. Returns false if it isn't a link.
    /// </summary>
    public bool Watch(string text, bool together = false)
    {
        if (TwitchChannel.IsLink(text))
            return plugin.Twitch.Watch(text);

        // A watch party's invite joins the party: its page has nothing to show on the TV.
        if (HighPerformance.FindW2gLink(text) is { } room)
        {
            plugin.HighPerformance.Join(room);
            return true;
        }

        if (VideoLink.Parse(text) is not { } url)
        {
            Notify.Error("That isn't a link", "Paste the link of the page the video is on.");
            return false;
        }

        if (together && !CanShare)
        {
            WhyNotTogether();
            return false;
        }

        return Open(url.AbsoluteUri, together ? ManagedOps.LinkShare : null);
    }

    /// <summary>Opens the video a friend shares with the party, kept in step with theirs.</summary>
    public bool JoinShared()
    {
        var sync = Sync;
        if (!HasOffer || VideoLink.Parse(sync.OfferUrl) is not { } url)
        {
            Notify.Warning("Nobody is sharing a video right now");
            return false;
        }

        handledOffers.Add(sync.OfferSession);
        joiningBy = sync.OfferBy;
        return Open(url.AbsoluteUri, ManagedOps.LinkJoin + sync.OfferSession);
    }

    /// <summary>Puts the link on your TV on your friends' TVs too.</summary>
    public void Share()
    {
        if (!Active || Sharing)
            return;
        if (!CanShare)
        {
            WhyNotTogether();
            return;
        }

        plugin.Host.Send(HostCommand.Managed(ManagedOps.Sync, ManagedOps.SyncShare));
    }

    private void WhyNotTogether()
    {
        if (!InParty)
            Notify.Warning("Start or join a party first", "Watching together is for the friends in your party.");
        else if (!plugin.Configuration.WatchTogether)
            Notify.Warning("Watching links together is off", "Turn it on in Matinee's Settings.");
        else
            Notify.Warning("Watching links together isn't ready yet", "This version of Matinee has no sync relay set.");
    }

    private bool Open(string url, string? mode)
    {
        var browser = Browsers.Resolve(plugin.Configuration.Browser);
        if (browser == null)
        {
            Notify.Error("No browser found", "Matinee is made for Brave: install it from brave.com.");
            return false;
        }

        plugin.Host.StartHost();
        plugin.HighPerformance.PutScreenUp();
        if (!Active)
        {
            // A browser starting up would otherwise pull focus away from the game.
            LockSetForegroundWindow(LsfwLock);
            foregroundLockUntil = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        }

        wanted = url;
        announced = "";
        stuckReported = false;
        protectedReported = false;
        if (mode == null || !mode.StartsWith(ManagedOps.LinkJoin, StringComparison.Ordinal))
            joiningBy = "";
        plugin.Host.Send(HostCommand.Managed(ManagedOps.Link, wanted, ProfileDirectory(browser), browser.Id, plugin.Video.AdapterLuid.ToString(), mode));
        return true;
    }

    /// <summary>Takes the video off the TV: back to the party if you are in one, else everything closes.</summary>
    public void Stop()
    {
        wanted = "";
        bringToFront = false;
        if (plugin.HighPerformance.Active)
            plugin.Host.Send(HostCommand.Managed(ManagedOps.StreamStop));
        else
            plugin.Host.StopHost();
    }

    /// <summary>Shows the page on your monitor (to click something on it); the TV is blank until you pop back in.</summary>
    public void PopOut()
    {
        if (!Active)
            return;
        plugin.Host.Send(HostCommand.Managed(ManagedOps.Show, ManagedOps.StreamTarget));
        bringToFront = true;
    }

    /// <summary>Back off-screen: only the video on the TV again.</summary>
    public void PopIn() => plugin.Host.Send(HostCommand.Managed(ManagedOps.Hide, ManagedOps.StreamTarget));

    public void TogglePop()
    {
        if (Status.Shown)
            PopIn();
        else
            PopOut();
    }

    /// <summary>"play", "pause", <see cref="PlaybackCommands.Toggle"/>, or a seek/skip from <see cref="PlaybackCommands"/>.</summary>
    public void Control(string command)
    {
        if (Active)
            plugin.Host.Send(HostCommand.Managed(ManagedOps.StreamControl, command));
    }

    /// <summary>/matinee seek for the link: "1:23", "83", "+10" or "-10".</summary>
    public void SeekText(string text)
    {
        text = text.Trim();
        if ((text.StartsWith('+') || text.StartsWith('-'))
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var delta))
        {
            Control(PlaybackCommands.Skip(delta));
            return;
        }

        var seconds = 0.0;
        foreach (var part in text.Split(':'))
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
            {
                Notify.Chat("Usage: /matinee seek 1:23 | 83 | +10 | -10");
                return;
            }

            seconds = (seconds * 60) + n;
        }

        Control(PlaybackCommands.Seek(seconds));
    }

    /// <summary>Runs every framework tick: focus handling and the notices.</summary>
    public void Tick()
    {
        var status = Status;
        WasActive = Active;

        if (foregroundLockUntil != DateTime.MinValue
            && (status.State is "ready" or "error" || DateTime.UtcNow > foregroundLockUntil || bringToFront))
        {
            LockSetForegroundWindow(LsfwUnlock);
            foregroundLockUntil = DateTime.MinValue;
        }

        // The game owns the foreground, so it is allowed to hand it to the popped-out window.
        if (bringToFront && status.Shown && status.Hwnd != 0)
        {
            SetForegroundWindow((nint)status.Hwnd);
            bringToFront = false;
        }

        TickTogether();
        if (status.Kind != StreamKinds.Link)
            return;

        // Notices name no site or title: they also go to the chat log. Friends' names are fine.
        if (Active && status.State == "ready" && status.Url == wanted && wanted.Length > 0 && wanted != announced && string.IsNullOrEmpty(status.Error))
        {
            announced = wanted;
            Notify.Success(Sharing ? "The video is on everyone's TV"
                : Following ? $"Watching together with {SharedBy}"
                : InParty ? "The video is on your TV (just you)"
                : "The video is on the TV");
        }

        if (status.Stuck && !stuckReported)
        {
            stuckReported = true;
            Notify.Warning("Nothing is playing yet", "The site may want a click first, like an age check or its play button: press Pop out, start the video on the page, then Pop in.");
        }
        else if (!status.Stuck)
        {
            stuckReported = false;
        }

        if (status.Protected && !protectedReported)
        {
            protectedReported = true;
            Notify.Warning("This video is copy-protected", "The site protects it, so the TV can only show black. Sharing the app shows black too.");
        }

        if (status.Error != lastError)
        {
            lastError = status.Error;
            if (!string.IsNullOrEmpty(status.Error))
                Notify.Error("Video link problem", status.Error);
        }
    }

    // The relay (told to every new helper), friends' shares, and the end of the one you follow.
    private void TickTogether()
    {
        var host = plugin.Host;
        if (!host.HelperAlive)
            return;

        var sync = Sync;
        var relay = RelayAddress;
        var name = plugin.HighPerformance.ResolveName() ?? toldName;
        if ((sync.Relay != relay || name != toldName) && DateTime.UtcNow >= nextRelayTell)
        {
            host.Send(HostCommand.Managed(ManagedOps.Sync, ManagedOps.SyncRelay, relay, name));
            toldName = name;
            nextRelayTell = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        }

        if (Following)
            followed = sync.Session;

        // Shared while already on your TV: say so (when opened to share, the "on the TV" notice says it).
        if (Sharing && sync.Session != sharedNotice)
        {
            sharedNotice = sync.Session;
            if (announced.Length > 0 && announced == wanted)
                Notify.Success("The video is on everyone's TV");
        }

        // The friend who shared it stopped it: back to the party.
        if (followed.Length > 0 && sync.Ended == followed)
        {
            followed = "";
            if (Active && sync.Role.Length == 0)
            {
                Notify.Info("The shared video ended", "Back to the party.");
                Stop();
            }
        }

        // A friend shares a video: on your TV by itself if you're watching the party, else offered (once).
        if (HasOffer && handledOffers.Add(sync.OfferSession))
        {
            var onParty = !Active && !plugin.Twitch.Active && !plugin.WindowShare.Active;
            if (plugin.Configuration.OpenSharedLinks && onParty)
                JoinShared();
            else
                Notify.Info($"{OfferBy} is sharing a video with the party", "To watch it with them: Watch together in Matinee, or /matinee link join.");
        }
    }

    private const uint LsfwLock = 1;
    private const uint LsfwUnlock = 2;

    [DllImport("user32.dll")]
    private static extern bool LockSetForegroundWindow(uint uLockCode);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);
}
