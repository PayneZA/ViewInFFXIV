using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ViewInFFXIV.Host;

/// <summary>What the player page says about its video, a few times a second.</summary>
internal sealed record PlayerReport
{
    public string Id { get; init; } = "";
    /// <summary>YouTube's player state: -1 unstarted, 0 ended, 1 playing, 2 paused, 3 buffering, 5 cued.</summary>
    public int State { get; init; } = -1;
    public double Time { get; init; }
    public double Duration { get; init; }
    public double Rate { get; init; } = 1;
    public bool Live { get; init; }
    public string Title { get; init; } = "";
    public string Author { get; init; } = "";
    public string Quality { get; init; } = "";
    public bool HasSubtitles { get; init; }
    /// <summary>YouTube's error code for this video, 0 for none.</summary>
    public int Error { get; init; }
    /// <summary>The page's inner size in device pixels.</summary>
    public double Width { get; init; }
    public double Height { get; init; }

    [JsonIgnore]
    public DateTime ReceivedUtc { get; init; }

    /// <summary>Where the video is now, counting on from when the page said so.</summary>
    [JsonIgnore]
    public double Now => Time + (State == 1 ? (DateTime.UtcNow - ReceivedUtc).TotalSeconds * Rate : 0);
}

/// <summary>
/// Matinee's own page with nothing on it but YouTube's official embedded player, served on this PC only. The page
/// connects back over a WebSocket: commands go to it, reports come from it. That is all the control there is, so the
/// browser showing it is an ordinary one (YouTube stops a video after a minute in a browser run through DevTools).
/// </summary>
internal sealed class PlayerPage : IDisposable
{
    private const string Html = """
        <!doctype html><meta charset="utf-8"><title>Matinee</title>
        <style>html,body,#player{margin:0;width:100%;height:100%;border:0;background:#000;overflow:hidden}</style>
        <div id="player"></div>
        <script>
        let player, ready = false, wanted = null, error = 0, volume = 100, subtitles = null, subtitlesFor = '';
        const socket = new WebSocket(location.href.replace('http', 'ws') + 'socket');
        const load = () => { error = 0; subtitlesFor = ''; player.loadVideoById({ videoId: wanted.id, startSeconds: wanted.time }); };

        const showSubtitles = async () => {
          if (subtitles === null) return;
          if (!subtitles) { player.setOption('captions', 'track', {}); return; }
          const sleep = ms => new Promise(r => setTimeout(r, ms));
          const tracks = () => player.getOption('captions', 'tracklist') || [];
          // The track list arrives with YouTube's caption module (and stays empty for auto-generated-only videos).
          player.loadModule('captions');
          for (let i = 0; i < 15 && !tracks().length; i++) await sleep(100);
          // English, else auto-generated English, else the first track translated to English.
          const list = tracks(), en = list.find(t => t.languageCode.startsWith('en') && !t.kind) || list.find(t => t.languageCode.startsWith('en'));
          let track = { languageCode: 'en' };
          if (en) { track = { languageCode: en.languageCode }; if (en.kind) track.kind = en.kind; }
          else if (list[0]) { track = { languageCode: list[0].languageCode, translationLanguage: { languageCode: 'en' } }; if (list[0].kind) track.kind = list[0].kind; }
          player.setOption('captions', 'track', track);
        };

        const commands = {
          open(m) {
            wanted = m;
            if (ready) load();
            else if (!player && window.YT?.Player) create();
          },
          close() { wanted = null; if (ready) player.stopVideo(); },
          play() { player.playVideo(); },
          pause() { player.pauseVideo(); },
          seek(m) { player.seekTo(m.time, true); },
          rate(m) { player.setPlaybackRate(m.rate); },
          volume(m) { volume = m.volume; if (ready) { player.unMute(); player.setVolume(volume); } },
          subtitles(m) { subtitles = m.on; if (ready && wanted) showSubtitles(); },
        };
        socket.onmessage = e => {
          const m = JSON.parse(e.data);
          if (m.op === 'open' || m.op === 'close' || m.op === 'volume' || m.op === 'subtitles' || ready) commands[m.op]?.(m);
        };

        function create() {
          const first = wanted;
          player = new YT.Player('player', {
            width: '100%', height: '100%', videoId: first.id,
            playerVars: { autoplay: 1, controls: 0, disablekb: 1, playsinline: 1, rel: 0, iv_load_policy: 3, start: Math.floor(first.time) },
            events: {
              onReady() { ready = true; player.setVolume(volume); if (wanted && wanted !== first) load(); },
              onError(e) { error = e.data; },
              onStateChange(e) {
                // Subtitle choices are forgotten per video, and YouTube may put its own on a moment after the start.
                if (e.data !== 1 || !wanted || subtitlesFor === wanted.id) return;
                subtitlesFor = wanted.id;
                showSubtitles();
                setTimeout(showSubtitles, 4000);
              },
            },
          });
        }
        window.onYouTubeIframeAPIReady = () => { if (wanted && !player) create(); };

        setInterval(() => {
          if (socket.readyState !== 1) return;
          const report = { width: innerWidth * devicePixelRatio, height: innerHeight * devicePixelRatio, error };
          if (ready && wanted) {
            const d = player.getVideoData() || {};
            Object.assign(report, {
              id: error ? wanted.id : d.video_id || '', title: d.title || '', author: d.author || '', live: !!d.isLive,
              state: player.getPlayerState(), time: player.getCurrentTime() || 0, duration: player.getDuration() || 0,
              rate: player.getPlaybackRate() || 1, quality: player.getPlaybackQuality() || '',
              hasSubtitles: (player.getOption('captions', 'tracklist') || []).length > 0,
            });
          }
          socket.send(JSON.stringify(report));
        }, 250);
        </script>
        <script src="https://www.youtube.com/iframe_api"></script>
        """;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    // Other pages and programs on this PC don't know the path, and the page's origin is checked too.
    private readonly string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim sending = new(1, 1);
    private readonly HttpListener listener;
    private readonly string origin;
    private volatile WebSocket? socket;
    private volatile PlayerReport? report;

    public PlayerPage()
    {
        (listener, origin) = Listen();
        _ = Task.Run(ServeAsync);
    }

    public string Url => $"{origin}/{secret}/";

    /// <summary>Counts the page's connections: a new one is a fresh page that knows nothing yet.</summary>
    public int Connection { get; private set; }

    /// <summary>The page's latest report, or null while it isn't there (or went quiet).</summary>
    public PlayerReport? Report => socket is { State: WebSocketState.Open } && report is { } r && DateTime.UtcNow - r.ReceivedUtc < TimeSpan.FromSeconds(4) ? r : null;

    public async Task SendAsync(object command, CancellationToken ct)
    {
        if (socket is not { State: WebSocketState.Open } open)
            return;
        await sending.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await open.SendAsync(JsonSerializer.SerializeToUtf8Bytes(command, Json), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            // the page went away; the next one is told everything afresh
        }
        finally
        {
            sending.Release();
        }
    }

    private static (HttpListener Listener, string Origin) Listen()
    {
        // YouTube's player needs a real web origin; localhost is one, and Windows lets anyone serve it.
        for (var attempt = 0; ; attempt++)
        {
            var origin = $"http://localhost:{RandomNumberGenerator.GetInt32(49152, 65536)}";
            var listener = new HttpListener();
            listener.Prefixes.Add(origin + "/");
            try
            {
                listener.Start();
                return (listener, origin);
            }
            catch (HttpListenerException) when (attempt < 20)
            {
                listener.Close(); // the port is taken
            }
        }
    }

    private async Task ServeAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception) when (stop.IsCancellationRequested || !listener.IsListening)
            {
                return;
            }
            catch (HttpListenerException)
            {
                continue;
            }

            _ = Task.Run(() => AnswerAsync(context));
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        try
        {
            var path = context.Request.Url?.AbsolutePath;
            if (path == $"/{secret}/socket" && context.Request.IsWebSocketRequest && context.Request.Headers["Origin"] == origin)
            {
                var accepted = await context.AcceptWebSocketAsync(null).ConfigureAwait(false);
                await ReceiveAsync(accepted.WebSocket).ConfigureAwait(false);
                return;
            }

            if (path == $"/{secret}/")
            {
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.Headers["Cache-Control"] = "no-store";
                // YouTube refuses to play when it isn't told which site embeds it. The path stays private.
                context.Response.Headers["Referrer-Policy"] = "strict-origin";
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(Html), stop.Token).ConfigureAwait(false);
            }
            else
            {
                context.Response.StatusCode = 404;
            }

            context.Response.Close();
        }
        catch
        {
            // the browser went away
        }
    }

    private async Task ReceiveAsync(WebSocket connected)
    {
        report = null;
        socket = connected;
        Connection++;
        var buffer = new byte[16 * 1024];
        try
        {
            while (connected.State == WebSocketState.Open)
            {
                var length = 0;
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await connected.ReceiveAsync(buffer.AsMemory(length), stop.Token).ConfigureAwait(false);
                    length += part.Count;
                }
                while (!part.EndOfMessage && length < buffer.Length);

                if (part.MessageType == WebSocketMessageType.Close || !part.EndOfMessage)
                    break;
                if (JsonSerializer.Deserialize<PlayerReport>(buffer.AsSpan(0, length), Json) is { } said && socket == connected)
                    report = said with { ReceivedUtc = DateTime.UtcNow };
            }
        }
        finally
        {
            connected.Dispose();
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Close();
        socket?.Dispose();
    }
}
