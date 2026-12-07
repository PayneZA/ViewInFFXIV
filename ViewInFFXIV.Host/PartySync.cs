using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using ViewInFFXIV.Shared;

namespace ViewInFFXIV.Host;

/// <summary>
/// Watching a video link together with the party. The players in a party meet on Matinee's relay (relay/ in the
/// repository) in a room named after their w2g room; everything they say there is encrypted with a key taken from the
/// room's invite link, which the relay never sees.
/// <para>
/// Protocol, version 1. A room is <c>/v1/rooms/&lt;id&gt;</c>, where id and key come from the room's key in the invite
/// (HKDF-SHA256, salt "matinee-sync-v1", info "room" for 16 bytes of id, "key" for a 32-byte AES-GCM key). Each
/// message is base64(nonce 12 | ciphertext | tag 16) of a JSON object {v: 1, t, from, …}:
/// <list type="bullet">
/// <item><c>hello</c>: someone arrived; whoever shares answers with a <c>share</c> right away.</item>
/// <item><c>share</c> {sid, url, by, seq, playing, pos, dur, live}: the one who shares, every 2 s while their video is
/// on (not while popped out). Friends who aren't watching it see it as an offer.</item>
/// <item><c>act</c> {sid, seq, playing, pos}: someone in the session pressed play, pause or seek. Only the buttons
/// do this: a page that starts or stops its own video, and the corrections below, never tell anyone.</item>
/// <item><c>end</c> {sid}: the one who shares stopped it for everyone.</item>
/// </list>
/// seq orders what happened: a <c>share</c> or <c>act</c> older than the last one heard is ignored. Followers jump
/// when more than 1.5 s off the one who shares (measured from when the message arrived, never from another PC's
/// clock), only while both videos have the same length (an ad on one PC doesn't drag the other), and never while
/// popped out.
/// </para>
/// </summary>
internal sealed class PartySync : IDisposable
{
    private const int Version = 1;
    private static readonly byte[] Salt = "matinee-sync-v1"u8.ToArray();
    private static readonly TimeSpan Beat = TimeSpan.FromSeconds(2);
    // No word from the one sharing for this long: stop correcting (they popped out, or are gone).
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan OfferFor = TimeSpan.FromSeconds(10);
    private const double SeekOver = 1.5;
    private const double ApplyOver = 0.5;
    private static readonly TimeSpan SeekCooldown = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan PlayCooldown = TimeSpan.FromSeconds(2);
    private const double SameLength = 2;

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly LinkPlayer link;
    private readonly ManagedBrowser stream;
    private readonly Func<string> roomUrl;
    // The link on the TV (or being opened), else empty.
    private readonly Func<string> currentLink;
    private readonly bool developer = Environment.GetEnvironmentVariable("VIEWINFFXIV_INSTANCE") is { Length: > 0 };
    private readonly string me = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
    private readonly object gate = new();
    private readonly SemaphoreSlim ticking = new(1, 1);
    private readonly CancellationTokenSource life = new();

    private volatile string relay = "";
    private volatile string name = "";
    private volatile string developerRoom = "";

    // The connection (under gate).
    private ClientWebSocket? socket;
    private Channel<string>? outbox;
    private string connectedTo = "";
    private byte[]? key;
    private volatile string state = "off";
    private volatile int peers;

    // Your part in a session (under gate).
    private string role = "";
    private string sid = "";
    private string sessionUrl = "";
    private string by = "";
    private long seq;
    private string lastActFrom = "";
    private long lastBeat;
    private bool beatNow;
    private (bool Playing, double Position)? apply;

    // Following: the sharer's video as last heard, and when it arrived here.
    private bool refKnown;
    private bool refPlaying;
    private double refPos;
    private double refDur;
    private bool refLive;
    private long refAt;
    private long seekAfter;
    private long playAfter;
    private bool inSync;
    private string note = "";

    // A friend's share you aren't in.
    private string offerSid = "";
    private string offerUrl = "";
    private string offerBy = "";
    private long offerAt;
    private string ended = "";

    public PartySync(LinkPlayer link, ManagedBrowser stream, Func<string> roomUrl, Func<string> currentLink)
    {
        this.link = link;
        this.stream = stream;
        this.roomUrl = roomUrl;
        this.currentLink = currentLink;
        _ = Task.Run(() => RunAsync(life.Token));
    }

    /// <summary>The relay to meet on (empty: stay off it) and your name, shown to friends when you share.</summary>
    public void Configure(string? address, string? yourName)
    {
        relay = (address ?? "").Trim();
        name = Clean(yourName);
    }

    /// <summary>Developer helpers only: a room to meet in without a party.</summary>
    public void SetDeveloperRoom(string? room)
    {
        if (developer)
            developerRoom = room?.Trim() ?? "";
    }

    /// <summary>Opening a link for you only, or Twitch, or stopping: you leave the session (or end it, if yours).</summary>
    public void Detach()
    {
        lock (gate)
            DetachLocked(announce: true);
    }

    /// <summary>The link now on your TV is shared with the party.</summary>
    public void StartSharing(string url)
    {
        lock (gate)
        {
            DetachLocked(announce: true);
            role = SyncRoles.Sharing;
            sid = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
            sessionUrl = url;
            by = name;
            seq = 0;
            lastActFrom = "";
            beatNow = true;
            note = "Sharing with the party";
        }
    }

    /// <summary>Shares what is on your TV now. False when no link is.</summary>
    public bool ShareCurrent()
    {
        var url = currentLink();
        if (url.Length == 0)
            return false;
        lock (gate)
        {
            if (role == SyncRoles.Sharing && sessionUrl == url)
                return true;
        }

        StartSharing(url);
        return true;
    }

    /// <summary>Opening a friend's shared link: follow their video.</summary>
    public void Join(string session, string url)
    {
        lock (gate)
        {
            DetachLocked(announce: true);
            role = SyncRoles.Following;
            sid = session;
            sessionUrl = url;
            by = offerSid == session ? offerBy : "";
            seq = 0;
            lastActFrom = "";
            refKnown = false;
            seekAfter = playAfter = 0;
            note = "Waiting to hear from the one sharing";
            if (offerSid == session)
                offerSid = offerUrl = offerBy = "";
            SendLocked(new Message { T = "hello" });
        }
    }

    /// <summary>You pressed play, pause or seek on the video: everyone in the session does the same.</summary>
    public void UserAction(bool paused, double position)
    {
        lock (gate)
        {
            if (role.Length == 0 || !double.IsFinite(position))
                return;
            var now = Stopwatch.GetTimestamp();
            seq++;
            lastActFrom = me;
            SendLocked(new Message { T = "act", Sid = sid, Seq = seq, Playing = !paused, Pos = position });
            if (role == SyncRoles.Following)
            {
                // You are the reference now, until the one sharing says otherwise.
                SetReference(!paused, position, refDur, refLive, now);
                seekAfter = now + Ticks(SeekCooldown);
                playAfter = now + Ticks(PlayCooldown);
            }
            else
            {
                lastBeat = now;
            }
        }
    }

    public PartySyncStatus Status()
    {
        lock (gate)
        {
            return new PartySyncStatus
            {
                State = state,
                Relay = relay,
                Peers = peers,
                Role = role,
                Session = sid,
                By = by,
                InSync = inSync,
                OfferSession = offerSid,
                OfferUrl = offerUrl,
                OfferBy = offerBy,
                Ended = ended,
                Note = note,
            };
        }
    }

    /// <summary>Every second, after the link was read: the heartbeat, or the corrections.</summary>
    public async Task TickAsync()
    {
        if (!await ticking.WaitAsync(0).ConfigureAwait(false))
            return;

        try
        {
            // A different party (or none, or another relay): this connection is for the old one.
            var target = Target();
            ClientWebSocket? stale = null;
            lock (gate)
            {
                if (socket != null && target?.Id != connectedTo)
                    stale = socket;
            }

            stale?.Abort();

            var commands = new List<string>();
            var sharing = false;
            lock (gate)
            {
                var now = Stopwatch.GetTimestamp();
                if (offerSid.Length > 0 && Stopwatch.GetElapsedTime(offerAt, now) > OfferFor)
                    offerSid = offerUrl = offerBy = "";

                // The link went off the TV some other way (another link, a shared window, the helper stopping it).
                if (role.Length > 0 && currentLink() != sessionUrl)
                    DetachLocked(announce: true);

                if (role == SyncRoles.Sharing)
                {
                    sharing = true;
                    if (apply is { } a)
                    {
                        apply = null;
                        Apply(a.Playing, a.Position, ApplyOver, commands);
                        beatNow = true;
                    }
                    else if (beatNow || Stopwatch.GetElapsedTime(lastBeat, now) >= Beat)
                    {
                        BeatLocked(now);
                    }

                    var others = Math.Max(0, peers - 1);
                    note = state != "on" ? "Sharing, but not connected to the relay"
                        : stream.Shown ? "Sharing; popped out, so friends hold where they are"
                        : $"Sharing with the party ({others} other player{(others == 1 ? "" : "s")} connected)";
                }
                else if (role == SyncRoles.Following)
                {
                    Correct(now, commands);
                }
                else
                {
                    inSync = false;
                    note = state == "on" ? "" : state == "connecting" ? "Connecting to the relay" : "";
                }
            }

            foreach (var command in commands)
                await link.ControlAsync(stream, command).ConfigureAwait(false);

            if (sharing && commands.Count > 0)
            {
                lock (gate)
                    BeatLocked(Stopwatch.GetTimestamp());
            }
        }
        catch
        {
            // the page is busy; next second
        }
        finally
        {
            ticking.Release();
        }
    }

    public void Dispose()
    {
        lock (gate)
            DetachLocked(announce: true);
        life.Cancel();
        lock (gate)
            socket?.Abort();
    }

    /// <summary>The key of a w2g room in any of its links: "w2g.tv/?r=KEY", "…?room_id=KEY", "…/rooms/KEY".</summary>
    internal static string? RoomKey(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return null;
        var host = uri.Host.ToLowerInvariant();
        if (host != "w2g.tv" && !host.EndsWith(".w2g.tv", StringComparison.Ordinal))
            return null;

        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && part[..eq] is "r" or "room_id")
                return Valid(Uri.UnescapeDataString(part[(eq + 1)..]));
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var i = Array.FindIndex(segments, s => s is "rooms" or "room");
        return i >= 0 && i + 1 < segments.Length ? Valid(segments[i + 1]) : null;

        static string? Valid(string k) =>
            k.Length is >= 6 and <= 64 && k.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? k : null;
    }

    /// <summary>
    /// A link a friend sent, if it is safe to open: a web page on the internet, not one in your home network or on
    /// your PC, and not w2g or YouTube (those belong to the party itself).
    /// </summary>
    internal Uri? SafeLink(string? text)
    {
        if (text is null || text.Length > 2048 || !Uri.TryCreate(text, UriKind.Absolute, out var uri))
            return null;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp || uri.UserInfo.Length > 0)
            return null;

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (VideoLink.IsYouTube(uri) || host == "w2g.tv" || host.EndsWith(".w2g.tv", StringComparison.Ordinal))
            return null;
        if (developer)
            return uri;

        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip))
            return IsPublic(ip) ? uri : null;
        return !host.Contains('.') || host == "localhost"
            || new[] { ".localhost", ".local", ".lan", ".internal", ".home.arpa", ".intranet", ".corp" }.Any(s => host.EndsWith(s, StringComparison.Ordinal))
            ? null
            : uri;
    }

    private static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return false;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return !(ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6Multicast);

        var b = ip.GetAddressBytes();
        return !(b[0] is 0 or 10 or 127 || b[0] >= 224
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 100 && b[1] is >= 64 and <= 127));
    }

    private void DetachLocked(bool announce)
    {
        if (announce && role == SyncRoles.Sharing)
            SendLocked(new Message { T = "end", Sid = sid });
        role = "";
        sid = "";
        sessionUrl = "";
        by = "";
        refKnown = false;
        inSync = false;
        apply = null;
        link.HoldKick = false;
    }

    private void BeatLocked(long now)
    {
        if (role != SyncRoles.Sharing || stream.Shown || link.SampledAt == 0)
            return;
        var playing = link.Picture && !link.Paused;
        var position = link.Position + (playing ? Stopwatch.GetElapsedTime(link.SampledAt, now).TotalSeconds : 0);
        if (!double.IsFinite(position) || !double.IsFinite(link.Duration))
            return;
        SendLocked(new Message
        {
            T = "share",
            Sid = sid,
            Url = sessionUrl,
            By = by,
            Seq = seq,
            Playing = playing,
            Pos = position,
            Dur = link.Duration,
            Live = link.Live,
        });
        lastBeat = now;
        beatNow = false;
    }

    // Following: hold the video to the sharer's.
    private void Correct(long now, List<string> commands)
    {
        inSync = false;
        link.HoldKick = refKnown && !refPlaying;
        if (!refKnown)
        {
            note = "Waiting to hear from the one sharing";
            return;
        }

        if (Stopwatch.GetElapsedTime(refAt, now) > Stale)
        {
            note = "No word from the one sharing (popped out, or gone)";
            return;
        }

        if (stream.Shown)
        {
            note = "Popped out: not syncing until you pop back in";
            return;
        }

        if (!link.Picture)
        {
            note = "Waiting for the video";
            return;
        }

        if (refLive != link.Live || (!refLive && (refDur <= 0 || link.Duration <= 0 || Math.Abs(refDur - link.Duration) > SameLength)))
        {
            note = "Waiting: the videos differ in length (an ad on one side?)";
            return;
        }

        var playing = !link.Paused;
        if (refPlaying != playing && now >= playAfter)
        {
            commands.Add(refPlaying ? "play" : "pause");
            playAfter = now + Ticks(PlayCooldown);
        }

        if (refLive)
        {
            inSync = refPlaying == playing;
            note = inSync ? "In sync" : "Matching play and pause";
            return;
        }

        var expected = Expected(now);
        var mine = link.Position + (playing ? Stopwatch.GetElapsedTime(link.SampledAt, now).TotalSeconds : 0);
        var gap = expected - mine;
        if (Math.Abs(gap) > SeekOver)
        {
            if (now >= seekAfter)
            {
                // A little ahead while playing: the jump itself takes a moment.
                commands.Insert(0, PlaybackCommands.Seek(Math.Round(Math.Min(refDur, expected + (refPlaying ? 0.3 : 0)), 2)));
                seekAfter = now + Ticks(SeekCooldown);
            }

            note = string.Create(CultureInfo.InvariantCulture, $"Catching up: {Math.Abs(gap):0.0} s {(gap > 0 ? "behind" : "ahead")}");
            return;
        }

        inSync = refPlaying == playing;
        note = inSync ? "In sync" : "Matching play and pause";
    }

    // Sharing: someone in the session pressed play, pause or seek.
    private void Apply(bool playing, double position, double over, List<string> commands)
    {
        if (!link.Live && double.IsFinite(position) && Math.Abs(position - link.Position) > over)
            commands.Add(PlaybackCommands.Seek(Math.Round(Math.Max(0, position), 2)));
        if (playing == link.Paused || !link.Picture)
            commands.Add(playing ? "play" : "pause");
    }

    private double Expected(long now)
    {
        var at = refPos + (refPlaying ? Stopwatch.GetElapsedTime(refAt, now).TotalSeconds : 0);
        return refDur > 0 ? Math.Clamp(at, 0, refDur) : Math.Max(0, at);
    }

    private void SetReference(bool playing, double position, double duration, bool live, long now)
    {
        refKnown = true;
        refPlaying = playing;
        refPos = Math.Clamp(position, 0, 1e7);
        refDur = double.IsFinite(duration) ? Math.Clamp(duration, 0, 1e7) : 0;
        refLive = live;
        refAt = now;
    }

    private void Handle(string text)
    {
        if (text == "pong")
            return;
        if (text.StartsWith('{'))
        {
            // The relay's own word: how many are connected.
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("sys", out var sys) && sys.GetString() == "peers")
                    peers = doc.RootElement.GetProperty("n").GetInt32();
            }
            catch (Exception)
            {
                // not for us
            }

            return;
        }

        Message? m;
        lock (gate)
        {
            if (key == null || OpenSealed(key, text) is not { } plain)
                return;
            try
            {
                m = JsonSerializer.Deserialize<Message>(plain, Json);
            }
            catch (JsonException)
            {
                return;
            }
        }

        if (m == null || m.V != Version || m.From.Length == 0 || m.From == me)
            return;
        if (!double.IsFinite(m.Pos) || !double.IsFinite(m.Dur))
            return;

        var prompt = false;
        lock (gate)
        {
            var now = Stopwatch.GetTimestamp();
            switch (m.T)
            {
                case "hello":
                    if (role == SyncRoles.Sharing)
                        BeatLocked(now);
                    break;

                case "share" when m.Sid is { Length: > 0 }:
                    if (role == SyncRoles.Following && m.Sid == sid)
                    {
                        if (m.Seq < seq)
                            break;
                        seq = m.Seq;
                        by = Clean(m.By);
                        SetReference(m.Playing, m.Pos, m.Dur, m.Live, now);
                    }
                    else if (m.Sid != sid && SafeLink(m.Url) is { } page)
                    {
                        offerSid = m.Sid;
                        offerUrl = page.AbsoluteUri;
                        offerBy = Clean(m.By);
                        offerAt = now;
                    }

                    break;

                case "act" when m.Sid is { Length: > 0 } && m.Sid == sid && role.Length > 0:
                    if (m.Seq < seq || (m.Seq == seq && string.CompareOrdinal(m.From, lastActFrom) <= 0))
                        break;
                    seq = m.Seq;
                    lastActFrom = m.From;
                    if (role == SyncRoles.Following)
                    {
                        SetReference(m.Playing, m.Pos, refDur, refLive, now);
                        seekAfter = playAfter = 0;
                    }
                    else
                    {
                        apply = (m.Playing, m.Pos);
                    }

                    prompt = true;
                    break;

                case "end" when m.Sid is { Length: > 0 }:
                    if (role == SyncRoles.Following && m.Sid == sid)
                    {
                        ended = sid;
                        DetachLocked(announce: false);
                        note = "The one sharing stopped the video";
                    }

                    if (offerSid == m.Sid)
                        offerSid = offerUrl = offerBy = "";
                    break;
            }
        }

        if (prompt)
            _ = TickAsync();
    }

    private void SendLocked(Message message)
    {
        if (outbox == null || key == null)
            return;
        message.From = me;
        outbox.Writer.TryWrite(Seal(key, JsonSerializer.SerializeToUtf8Bytes(message, Json)));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            if (Target() is not { } target)
            {
                state = "off";
                peers = 0;
                await Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                continue;
            }

            state = "connecting";
            var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
            var box = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connect.CancelAfter(TimeSpan.FromSeconds(15));
                    await ws.ConnectAsync(target.Uri, connect.Token).ConfigureAwait(false);
                }

                lock (gate)
                {
                    socket = ws;
                    outbox = box;
                    connectedTo = target.Id;
                    key = target.Key;
                    state = "on";
                    // Whoever shares answers with where their video is; if it's you, friends hear from you now.
                    SendLocked(new Message { T = "hello" });
                    beatNow = role == SyncRoles.Sharing;
                }

                backoff = TimeSpan.FromSeconds(1);
                var sender = SendAllAsync(ws, box.Reader, connection.Token);
                await ReceiveAllAsync(ws, ct).ConfigureAwait(false);
                await connection.CancelAsync().ConfigureAwait(false);
                await sender.ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // the relay is unreachable, or the connection dropped: try again in a moment
            }
            finally
            {
                lock (gate)
                {
                    if (socket == ws)
                    {
                        socket = null;
                        outbox = null;
                        connectedTo = "";
                    }
                }

                box.Writer.TryComplete();
                ws.Dispose();
                peers = 0;
            }

            if (ct.IsCancellationRequested)
                break;
            state = Target() == null ? "off" : "connecting";
            await Delay(backoff, ct).ConfigureAwait(false);
            backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2));
        }
    }

    private static async Task SendAllAsync(ClientWebSocket ws, ChannelReader<string> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var text in reader.ReadAllAsync(ct).ConfigureAwait(false))
                await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // closed: the receiver notices too
        }
    }

    private async Task ReceiveAllAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var message = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return;
            message.Write(buffer, 0, result.Count);
            if (message.Length > 64 * 1024)
                return;
            if (!result.EndOfMessage)
                continue;
            if (result.MessageType == WebSocketMessageType.Text)
                Handle(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
            message.SetLength(0);
        }
    }

    private sealed record Endpoint(Uri Uri, string Id, byte[] Key);

    // Where to meet: the relay's room for this party, or nothing (no relay, or no party).
    private Endpoint? Target()
    {
        var address = relay;
        if (address.Length == 0 || !Uri.TryCreate(address, UriKind.Absolute, out var r))
            return null;
        var room = RoomKey(roomUrl()) ?? (developerRoom.Length > 0 ? developerRoom : null);
        if (room == null)
            return null;

        // Encrypted or not, the relay is spoken to over TLS; plain only to a relay on this PC (for testing).
        var scheme = r.Scheme is "https" or "wss" ? "wss" : r.Scheme is "http" or "ws" && r.IsLoopback ? "ws" : null;
        if (scheme == null)
            return null;

        var ikm = Encoding.UTF8.GetBytes(room);
        var id = Convert.ToHexString(HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, Salt, "room"u8.ToArray())).ToLowerInvariant();
        var roomKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, Salt, "key"u8.ToArray());
        var uri = new Uri($"{scheme}://{r.Authority}{r.AbsolutePath.TrimEnd('/')}/v1/rooms/{id}");
        return new Endpoint(uri, uri.AbsoluteUri, roomKey);
    }

    private static string Seal(byte[] key, byte[] plain)
    {
        var output = new byte[12 + plain.Length + 16];
        RandomNumberGenerator.Fill(output.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(output.AsSpan(0, 12), plain, output.AsSpan(12, plain.Length), output.AsSpan(12 + plain.Length, 16), Salt);
        return Convert.ToBase64String(output);
    }

    private static byte[]? OpenSealed(byte[] key, string text)
    {
        byte[] data;
        try
        {
            data = Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            return null;
        }

        if (data.Length < 28)
            return null;
        var plain = new byte[data.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(12, plain.Length), data.AsSpan(data.Length - 16), plain, Salt);
            return plain;
        }
        catch (CryptographicException)
        {
            // another room's key, or tampered with
            return null;
        }
    }

    private static string Clean(string? text)
    {
        var clean = new string((text ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > 32 ? clean[..32] : clean;
    }

    private static long Ticks(TimeSpan span) => (long)(span.TotalSeconds * Stopwatch.Frequency);

    private static async Task Delay(TimeSpan span, CancellationToken ct)
    {
        try
        {
            await Task.Delay(span, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    private sealed class Message
    {
        [JsonPropertyName("v")]
        public int V { get; set; } = Version;

        [JsonPropertyName("t")]
        public string T { get; set; } = "";

        [JsonPropertyName("from")]
        public string From { get; set; } = "";

        [JsonPropertyName("sid")]
        public string? Sid { get; set; }

        [JsonPropertyName("url")]
        public string? Url { get; set; }

        [JsonPropertyName("by")]
        public string? By { get; set; }

        [JsonPropertyName("seq")]
        public long Seq { get; set; }

        [JsonPropertyName("playing")]
        public bool Playing { get; set; }

        [JsonPropertyName("pos")]
        public double Pos { get; set; }

        [JsonPropertyName("dur")]
        public double Dur { get; set; }

        [JsonPropertyName("live")]
        public bool Live { get; set; }
    }
}
