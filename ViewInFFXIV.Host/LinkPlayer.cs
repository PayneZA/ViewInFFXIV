using System.Globalization;
using System.Text.Json;
using ViewInFFXIV.Shared;

namespace ViewInFFXIV.Host;

/// <summary>
/// The video on any web page, on the TV. It knows no site: it finds the page's main video (the biggest one with a
/// picture, in the page, in a shadow root, or in a frame), lets only that show, stretched over the page, and covers the
/// page with our own black card until there is a picture. It never clicks the page: an age check, or a play button the
/// site insists on, is the user's to press, popped out. Windows the page opens by itself are closed.
/// </summary>
internal sealed class LinkPlayer : IStreamSource, IDisposable
{
    // No picture for this long (and not popped out): the page wants the user, e.g. an age check or a play button.
    private static readonly TimeSpan StuckAfter = TimeSpan.FromSeconds(15);

    // After opening, a paused video with a source is started for the user for this long (never after it played).
    private static readonly TimeSpan KickFor = TimeSpan.FromSeconds(20);

    // Shared by every script below. A video counts once its size is known (it keeps counting while it seeks).
    // The chosen element is tagged data-viewinffxiv=v, its ancestors =p (crossing shadow roots), our card =c.
    private const string Core = """
        const TAG = 'data-viewinffxiv';
        const roots = () => {
          const out = [document];
          const walk = root => {
            for (const e of root.querySelectorAll('*'))
              if (e.shadowRoot) { out.push(e.shadowRoot); walk(e.shadowRoot); }
          };
          walk(document);
          return out;
        };
        const all = (rs, sel) => rs.flatMap(r => [...r.querySelectorAll(sel)]);
        const picture = v => v.videoWidth > 0 && v.readyState >= 1;
        const box = e => e.getBoundingClientRect();
        const area = e => { const r = box(e); return r.width * r.height; };
        const big = e => { const r = box(e); return r.width >= 400 && r.height >= 225; };
        const playerShaped = e => { const r = box(e), a = r.width / Math.max(1, r.height); return big(e) && a >= 1.2 && a <= 2.6; };
        const parentOf = e => e.parentElement || (e.parentNode instanceof ShadowRoot ? e.parentNode.host : null);
        const tagged = rs => all(rs, `[${TAG}=v]`)[0] || null;
        const rank = v => (big(v) ? 4 : 0) + (v.paused ? 0 : 2);
        const better = (a, b) => !b || rank(a) > rank(b) || (rank(a) === rank(b) && area(a) > area(b));
        // The main video: the one on the TV while it still has a picture, unless a player-sized one beats it (it was a
        // small preview, or it stopped while another plays); else the biggest with a picture, preferring player-sized
        // and playing; else a player-sized frame. Its size on the page is noted when it is tagged, as stretched it
        // fills the page.
        const pick = rs => {
          const videos = all(rs, 'video');
          const cur = tagged(rs);
          const bigOther = playing => videos.filter(v => v !== cur && picture(v) && big(v) && (!playing || !v.paused))
            .reduce((b, v) => better(v, b) ? v : b, null);
          if (cur && cur.isConnected) {
            if (cur.tagName === 'IFRAME') return bigOther(true) || cur;
            if (picture(cur)) {
              if (cur.dataset.viewinffxivBig !== '1') return bigOther(false) || cur;
              return (cur.paused || cur.ended) && bigOther(true) || cur;
            }
          }
          let best = null;
          for (const v of videos) if (picture(v) && better(v, best)) best = v;
          let frame = null;
          for (const f of all(rs, 'iframe')) if (playerShaped(f) && (!frame || area(f) > area(frame))) frame = f;
          if (best && (big(best) || !frame || area(best) >= area(frame))) return best;
          return frame || best;
        };
        const current = rs => { const t = tagged(rs) || pick(rs); return t && t.tagName === 'VIDEO' ? t : null; };
        const hasSource = v => !!(v.srcObject || v.currentSrc || v.getAttribute('src') || v.querySelector('source[src]:not([src=""])'));
        // The biggest video that could play, picture or not (one that loads nothing until played).
        const startable = rs => all(rs, 'video').filter(hasSource).reduce((b, v) => !b || area(v) > area(b) ? v : b, null);
        """;

    // While parked: only the chosen video shows, fixed over the whole page; everything else is hidden in place (the
    // site's layout and its scripts are left alone). The :not(#vif-…) parts only raise our rules above the site's.
    private const string TheaterBody = """
        const STYLE = 'viewinffxiv-theater', CARD = 'viewinffxiv-card';
        const B = ':not(#vif-a):not(#vif-b):not(#vif-c)';
        const css = doc => `
          ${doc ? `html${B}, body${B} { background: #000 !important; overflow: hidden !important; cursor: none !important; }` : ''}
          ${doc ? 'body ' : ''}*:not([${TAG}])${B} { visibility: hidden !important; opacity: 0 !important; }
          [${TAG}]${B} { visibility: visible !important; opacity: 1 !important; }
          [${TAG}=p]${B} { transform: none !important; filter: none !important; backdrop-filter: none !important;
            perspective: none !important; contain: none !important; container-type: normal !important;
            content-visibility: visible !important; will-change: auto !important; clip-path: none !important; mask: none !important; }
          [${TAG}=v]${B} { position: fixed !important; inset: 0 !important; width: 100vw !important; height: 100vh !important;
            min-width: 0 !important; min-height: 0 !important; max-width: none !important; max-height: none !important;
            margin: 0 !important; padding: 0 !important; border: 0 !important; transform: none !important; filter: none !important;
            clip-path: none !important; display: block !important; z-index: 2147483646 !important; background: #000 !important;
            object-fit: contain !important; }
          #${CARD}${B} { position: fixed !important; inset: 0 !important; z-index: 2147483647 !important; background: #000 !important;
            color: #fff !important; display: flex !important; flex-direction: column; align-items: center; justify-content: center;
            gap: 1.4vh; font-family: 'Segoe UI', sans-serif; text-align: center; }
          #${CARD}${B} b { font-size: 6vh; font-weight: 600; }
          #${CARD}${B} span { font-size: 3vh; opacity: .6 !important; }`;
        const rs = roots();
        const card = document.getElementById(CARD);
        if (!on) {
          for (const r of rs) r.getElementById(STYLE)?.remove();
          for (const e of all(rs, `[${TAG}]`)) e.removeAttribute(TAG);
          card?.remove();
          return false;
        }
        const target = pick(rs);
        const keep = new Map();
        if (target) {
          keep.set(target, 'v');
          for (let p = parentOf(target); p; p = parentOf(p)) keep.set(p, 'p');
        }
        for (const e of all(rs, `[${TAG}]`)) if (!keep.has(e) && e.getAttribute(TAG) !== 'c') e.removeAttribute(TAG);
        for (const [e, t] of keep) {
          if (e.getAttribute(TAG) === t) continue;
          if (t === 'v') e.dataset.viewinffxivBig = big(e) ? '1' : '0';
          e.setAttribute(TAG, t);
        }
        const styled = new Set([document]);
        for (const e of keep.keys()) styled.add(e.getRootNode());
        for (const r of rs) {
          const existing = r.getElementById(STYLE);
          if (!styled.has(r)) { existing?.remove(); continue; }
          if (existing) continue;
          const s = document.createElement('style');
          s.id = STYLE;
          s.textContent = css(r === document);
          (r === document ? (document.head || document.documentElement) : r).append(s);
        }
        const v = target && target.tagName === 'VIDEO' ? target : null;
        if (target && (!v || picture(v))) { card?.remove(); return true; }
        let c = card;
        if (!c) {
          c = document.createElement('div');
          c.id = CARD;
          c.append(document.createElement('b'), document.createElement('span'));
          for (const e of [c, ...c.children]) e.setAttribute(TAG, 'c');
          (document.body || document.documentElement).append(c);
        }
        const big1 = 'Waiting for the video', small1 = 'Nothing playing? Pop out, start it on the page, then pop back in.';
        if (c.firstChild.textContent !== big1) c.firstChild.textContent = big1;
        if (c.lastChild.textContent !== small1) c.lastChild.textContent = small1;
        return true;
        """;

    // How the main video is doing. While popped out nothing is tagged, so it reads the video it would pick.
    private const string StateScript = "(() => {\n" + Core + """
          const rs = roots();
          const videos = all(rs, 'video');
          const t = tagged(rs) || pick(rs);
          const v = t && t.tagName === 'VIDEO' ? t : null;
          const d = v ? v.duration : NaN;
          return {
            kind: !t ? 'none' : v ? 'video' : 'frame',
            frame: t && !v ? (t.src || '') : '',
            videos: videos.length,
            pictured: videos.filter(picture).length,
            picture: !!v && picture(v),
            paused: !!v && (v.paused || v.ended),
            position: v ? v.currentTime || 0 : 0,
            duration: Number.isFinite(d) ? d : 0,
            live: d === Infinity,
            w: v ? v.videoWidth : 0,
            h: v ? v.videoHeight : 0,
            source: !v ? '' : v.srcObject ? 'stream' : (v.currentSrc || '').split(':')[0],
            protected: !!v && !!v.mediaKeys,
            web: /^https?:$/.test(location.protocol),
            title: (document.querySelector('meta[property="og:title"]')?.content || document.title || '').trim(),
            site: location.hostname.replace(/^www\./, ''),
          };
        })()
        """;

    // Starts the biggest paused video that has a source (once each); the page's own play button stays the user's.
    private const string KickScript = "(() => {\n" + Core + """
          let best = null;
          for (const v of all(roots(), 'video')) {
            if (!hasSource(v) || !v.paused || v.dataset.viewinffxivKicked || !(big(v) || v.getAttribute(TAG) === 'v')) continue;
            if (!best || area(v) > area(best)) best = v;
          }
          if (!best) return false;
          best.dataset.viewinffxivKicked = '1';
          best.play().catch(() => {});
          return true;
        })()
        """;

    private const string ControlScript = "(cmd => {\n" + Core + """
          const rs = roots();
          const v = current(rs) || (cmd === 'play' || cmd === 'toggle' ? startable(rs) : null);
          if (!v) return false;
          const play = () => v.play().catch(() => {});
          const to = s => { v.currentTime = Math.max(0, Number.isFinite(v.duration) ? Math.min(v.duration - 0.5, s) : s); };
          if (cmd === 'play') play();
          else if (cmd === 'pause') v.pause();
          else if (cmd === 'toggle') { if (v.paused || v.ended) play(); else v.pause(); }
          else if (cmd.startsWith('seek:')) to(Number(cmd.slice(5)));
          else if (cmd.startsWith('skip:')) to(v.currentTime + Number(cmd.slice(5)));
          return { paused: v.paused || v.ended, position: v.currentTime || 0 };
        })(__CMD__)
        """;

    // Spatial audio, as for YouTube: the video's sound through a gain and a stereo panner. A video loaded from another
    // site without CORS would play silent through Web Audio (for good: it can't be undone), so it only gets the gain as
    // its volume, without the pan.
    private const string AudioScript = "(() => {\n" + Core + """
          const v = current(roots());
          if (!v) return false;
          if (v.muted) v.muted = false;
          const level = Math.min(1, Math.max(0, __GAIN__));
          let a = window.__viewinffxivAudio;
          if (!a || a.video !== v) {
            const src = v.currentSrc || '';
            let same = false;
            try { same = !!src && new URL(src, location.href).origin === location.origin; } catch {}
            const safe = !!v.srcObject || src.startsWith('blob:') || src.startsWith('data:') || v.crossOrigin !== null || same;
            if (!safe) { if (v.volume !== level) v.volume = level; return true; }
            try {
              const ctx = a ? a.ctx : new AudioContext();
              const source = ctx.createMediaElementSource(v);
              const gain = ctx.createGain();
              const pan = ctx.createStereoPanner();
              source.connect(gain).connect(pan).connect(ctx.destination);
              a = window.__viewinffxivAudio = { ctx, video: v, gain, pan };
            } catch {
              if (v.volume !== level) v.volume = level;
              return true;
            }
          }
          if (v.volume !== 1) v.volume = 1;
          if (a.ctx.state === 'suspended') a.ctx.resume();
          const now = a.ctx.currentTime;
          a.gain.gain.setTargetAtTime(level, now, 0.15);
          a.pan.pan.setTargetAtTime(__PAN__, now, 0.15);
          return true;
        })()
        """;

    // In every page this browser loads: no window.open, so the page can't open windows (popunders) of its own.
    private const string PopupGuard = """
        (() => { try { Object.defineProperty(window, 'open', { value: () => null, writable: false, configurable: false }); } catch {} })();
        """;

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, CdpPage> frameTargets = new();
    private CdpPage? guardedPage;
    // The frame the video plays in ("" while it plays in the page itself).
    private string frameSrc = "";
    private double wantGain = 1;
    private double wantPan;
    private DateTime pictureSeenUtc = DateTime.UtcNow;
    private DateTime kickUntilUtc = DateTime.MinValue;
    private DateTime nextSweepUtc = DateTime.MinValue;

    public string Kind => StreamKinds.Link;

    /// <summary>The page opened ("" while none).</summary>
    public string Url { get; private set; } = "";

    public string Site { get; private set; } = "";

    public string Title { get; private set; } = "";

    public bool Picture { get; private set; }

    public bool Paused { get; private set; }

    public double Position { get; private set; }

    public double Duration { get; private set; }

    public bool Live { get; private set; }

    public bool Protected { get; private set; }

    public int VideoHeight { get; private set; }

    public bool Stuck { get; private set; }

    /// <summary>When the numbers above were read (<see cref="System.Diagnostics.Stopwatch"/> ticks).</summary>
    public long SampledAt { get; private set; }

    /// <summary>Following a friend's paused video: don't start it on our own.</summary>
    public bool HoldKick { get; set; }

    public string Diagnostics { get; private set; } = "";

    public string TheaterScript(bool on) => "(on => {\n" + Core + TheaterBody + "\n})(" + (on ? "true" : "false") + ")";

    // A fresh document (the page before it was marked), on the web, made clean.
    public string ReadyScript => $"location.protocol.startsWith('http') && !window.__viewinffxivLeft && ({TheaterScript(true)})";

    /// <summary>Opens the page.</summary>
    public async Task OpenAsync(CdpPage page, string url, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Reset();
            DropFrames();
            Url = url;
            Site = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? VideoLink.Site(uri) : "";
            pictureSeenUtc = DateTime.UtcNow;
            kickUntilUtc = DateTime.UtcNow + KickFor;
            if (!ReferenceEquals(guardedPage, page))
            {
                await page.AddScriptOnNewDocumentAsync(PopupGuard, ct).ConfigureAwait(false);
                guardedPage = page;
            }

            try
            {
                // Marks the page before, so ReadyScript waits for the new one.
                await page.EvalAsync("window.__viewinffxivLeft = true", ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // no page to mark
            }

            var result = await page.SendAsync("Page.navigate", new { url }, ct).ConfigureAwait(false);
            if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("errorText", out var error) && error.GetString() is { Length: > 0 } text)
                throw new InvalidOperationException(text.Contains("NAME_NOT_RESOLVED", StringComparison.Ordinal)
                    ? "That site wasn't found. Check the link."
                    : $"Couldn't open that page ({text}).");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Called every second while the stream browser runs.</summary>
    public async Task RefreshAsync(ManagedBrowser browser)
    {
        if (!browser.IsRunning || browser.OpenPage is not { } page || Url.Length == 0)
            return;
        if (!await gate.WaitAsync(0).ConfigureAwait(false))
            return;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var ct = cts.Token;
            var shown = browser.Shown;
            if (await page.EvalAsync(StateScript, ct).ConfigureAwait(false) is not { ValueKind: JsonValueKind.Object } top)
                return;

            // Not Brave's own pages (an error page calls itself "chromewebdata").
            if (top.TryGetProperty("web", out var web) && web.GetBoolean())
            {
                Title = Text(top, "title");
                Site = Text(top, "site");
            }

            var state = top;
            var src = Text(top, "kind") == "frame" ? Text(top, "frame") : "";
            if (src != frameSrc && frameSrc.Length > 0)
                await UndoFrameAsync(browser, page, frameSrc, ct).ConfigureAwait(false);
            frameSrc = src;
            var inFrame = src.Length > 0;
            if (inFrame
                && await EvalInFrameAsync(browser, page, src, TheaterScript(!shown) + ";\n" + StateScript, ct).ConfigureAwait(false) is { ValueKind: JsonValueKind.Object } inner)
                state = inner;

            Read(state, inFrame);
            var now = DateTime.UtcNow;
            if (Picture || shown)
                pictureSeenUtc = now;
            Stuck = !shown && now - pictureSeenUtc > StuckAfter;

            if (Picture && !Paused)
                kickUntilUtc = DateTime.MinValue;
            else if (!shown && now < kickUntilUtc && !HoldKick)
                await EvalHereAsync(browser, page, KickScript, ct).ConfigureAwait(false);

            var audio = AudioScript.Replace("__GAIN__", Js(wantGain)).Replace("__PAN__", Js(wantPan));
            await EvalHereAsync(browser, page, audio, ct).ConfigureAwait(false);

            if (now >= nextSweepUtc)
            {
                nextSweepUtc = now + TimeSpan.FromSeconds(2);
                await CloseStrayWindowsAsync(browser.Port, page, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // page is navigating or busy; try again next round
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// "play", "pause", "toggle", "seek:&lt;s&gt;" or "skip:&lt;s&gt;" on the video on the TV. Returns where the video is
    /// right after, or null if there was none.
    /// </summary>
    public async Task<(bool Paused, double Position)?> ControlAsync(ManagedBrowser browser, string command)
    {
        if (Normalize(command) is not { } cmd || !browser.IsRunning || browser.OpenPage is not { } page)
            return null;
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false))
            return null;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var result = await EvalHereAsync(browser, page, ControlScript.Replace("__CMD__", JsonSerializer.Serialize(cmd)), cts.Token).ConfigureAwait(false);
            if (cmd is "pause" or "toggle")
                kickUntilUtc = DateTime.MinValue;
            if (result is not { ValueKind: JsonValueKind.Object } after)
                return null;

            var paused = after.GetProperty("paused").GetBoolean();
            var position = after.GetProperty("position").GetDouble();
            // The video moved: what was read before no longer holds.
            Paused = Picture && paused;
            Position = position;
            SampledAt = System.Diagnostics.Stopwatch.GetTimestamp();
            return (paused, position);
        }
        finally
        {
            gate.Release();
        }
    }

    public void SetAudio(double gain, double pan)
    {
        wantGain = Math.Clamp(gain, 0, 1);
        wantPan = Math.Clamp(pan, -1, 1);
    }

    public void Fill(StreamStatus status, bool watching, bool shown)
    {
        status.Url = Url;
        status.Site = Site;
        status.Title = Title;
        status.Picture = watching && Picture;
        status.Playing = watching && Picture && !Paused;
        status.Paused = watching && Paused;
        status.Position = Position;
        status.Duration = Duration;
        status.Live = Live;
        status.Protected = watching && Protected;
        status.Stuck = watching && Stuck && !shown;
        status.VideoHeight = VideoHeight;
        status.Diagnostics = Diagnostics;
    }

    public void Reset()
    {
        Url = "";
        Site = "";
        Title = "";
        Picture = false;
        Paused = false;
        Position = 0;
        Duration = 0;
        Live = false;
        Protected = false;
        VideoHeight = 0;
        Stuck = false;
        SampledAt = 0;
        HoldKick = false;
        Diagnostics = "";
        frameSrc = "";
        kickUntilUtc = DateTime.MinValue;
    }

    public void Dispose()
    {
        Reset();
        DropFrames();
        gate.Dispose();
    }

    /// <summary>Lets go of frames attached to before. Only under the gate (or at the end), like every use of them.</summary>
    private void DropFrames()
    {
        foreach (var target in frameTargets.Values)
            target.Dispose();
        frameTargets.Clear();
    }

    private void Read(JsonElement s, bool inFrame)
    {
        Picture = s.GetProperty("picture").GetBoolean();
        Paused = Picture && s.GetProperty("paused").GetBoolean();
        Position = s.GetProperty("position").GetDouble();
        SampledAt = System.Diagnostics.Stopwatch.GetTimestamp();
        Duration = s.GetProperty("duration").GetDouble();
        Live = s.GetProperty("live").GetBoolean();
        Protected = s.GetProperty("protected").GetBoolean();
        VideoHeight = s.GetProperty("h").GetInt32();

        // Numbers only, never the page's link: this is pasted into chat to look into a site that misbehaves.
        var videos = s.GetProperty("videos").GetInt32();
        var pictured = s.GetProperty("pictured").GetInt32();
        var parts = new List<string> { $"{videos} video{(videos == 1 ? "" : "s")} on the page, {pictured} with a picture" };
        parts.Add(Picture ? $"showing {s.GetProperty("w").GetInt32()}x{VideoHeight}{(Paused ? ", paused" : ", playing")}" : "nothing showing");
        if (Picture)
        {
            parts.Add(Text(s, "source") switch
            {
                "blob" => "streamed by the page",
                "http" or "https" => "a plain video file",
                "stream" => "a live camera/call stream",
                "" => "no source",
                var other => other,
            });
            parts.Add(Protected ? "copy-protected (the TV shows black)" : "not protected");
        }

        parts.Add(inFrame && Uri.TryCreate(frameSrc, UriKind.Absolute, out var frame) ? $"in a frame from {frame.Host}" : "in the page itself");
        Diagnostics = string.Join(" · ", parts);
    }

    private Task<JsonElement?> EvalHereAsync(ManagedBrowser browser, CdpPage page, string script, CancellationToken ct) =>
        frameSrc.Length > 0 ? EvalInFrameAsync(browser, page, frameSrc, script, ct) : page.EvalAsync(script, ct);

    /// <summary>Runs the script in the frame the video plays in: through the page, or (a frame from another site, in
    /// its own process) attached to the frame itself.</summary>
    private async Task<JsonElement?> EvalInFrameAsync(ManagedBrowser browser, CdpPage page, string src, string script, CancellationToken ct)
    {
        if (!Uri.TryCreate(src, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return null;

        var prefix = uri.GetLeftPart(UriPartial.Path);
        try
        {
            if (await page.EvalInFrameAsync(prefix, script, ct).ConfigureAwait(false) is { } same)
                return same;
        }
        catch (InvalidOperationException)
        {
            // another site's frame
        }

        if (!frameTargets.TryGetValue(prefix, out var target) || !target.IsOpen)
        {
            target?.Dispose();
            frameTargets.Remove(prefix);
            target = await CdpPage.ConnectToTargetAsync(browser.Port, (type, url) => type == "iframe" && url.StartsWith(prefix, StringComparison.Ordinal), ct).ConfigureAwait(false);
            if (target == null)
                return null;
            frameTargets[prefix] = target;
        }

        return await target.EvalAsync(script, ct).ConfigureAwait(false);
    }

    /// <summary>The video left its frame: the frame's page goes back to how it was.</summary>
    private async Task UndoFrameAsync(ManagedBrowser browser, CdpPage page, string src, CancellationToken ct)
    {
        try
        {
            await EvalInFrameAsync(browser, page, src, TheaterScript(false), ct).ConfigureAwait(false);
        }
        catch
        {
            // the frame is gone
        }
    }

    /// <summary>Closes windows the page opened (popups and popunders) so none lands on your desktop.</summary>
    private static async Task CloseStrayWindowsAsync(int port, CdpPage page, CancellationToken ct)
    {
        if (port == 0 || page.TargetId.Length == 0)
            return;
        foreach (var (id, type, url) in await CdpPage.ListTargetsAsync(port, ct).ConfigureAwait(false))
        {
            if (type == "page" && id != page.TargetId && !url.StartsWith("devtools:", StringComparison.OrdinalIgnoreCase))
                await CdpPage.CloseTargetAsync(port, id, ct).ConfigureAwait(false);
        }
    }

    private static string? Normalize(string command)
    {
        command = command.Trim().ToLowerInvariant();
        if (command is "play" or "pause" or PlaybackCommands.Toggle)
            return command;
        var colon = command.IndexOf(':');
        if (colon < 0 || command[..colon] is not ("seek" or "skip")
            || !double.TryParse(command[(colon + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || !double.IsFinite(seconds))
            return null;
        return $"{command[..colon]}:{Js(seconds)}";
    }

    private static string Text(JsonElement s, string name) =>
        s.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string Js(double value) => value.ToString(CultureInfo.InvariantCulture);
}
