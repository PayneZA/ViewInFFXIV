using System.Diagnostics;
using System.Globalization;
using ViewInFFXIV.Shared;

namespace ViewInFFXIV.Host;

/// <summary>
/// Hidden helper window: owns the ViewInFFXIV browsers (the watch party's and the stream's), captures what is on
/// the TV (a window you share, else the stream, else the party) on the GPU and answers the plugin's pipe.
/// </summary>
internal sealed class HostForm : Form
{
    private static readonly string ExePath = Environment.ProcessPath ?? "";
    private static readonly long ExeStamp = File.GetLastWriteTimeUtc(ExePath).Ticks;

    private readonly PipeServer pipe;
    private readonly ManagedBrowser managed = new(W2g.TheaterScript, waitForAdBlock: true);
    // The party's YouTube video, in a browser of its own that follows the room.
    private readonly RoomPlayer player;
    // The stream browser (Twitch, or a video link): its own profile per source. While it runs, the TV shows it and the
    // party is muted here.
    private readonly ManagedBrowser stream;
    private readonly Twitch twitch = new();
    private readonly LinkPlayer link = new();
    // Watching the link together with the party.
    private readonly PartySync partySync;
    // The link on the TV, or being opened (set before the page loads, so a friend's session is joined in time).
    private volatile string linkTarget = "";
    // What the stream browser shows; switched only on the stream queue.
    private volatile IStreamSource streamSource;
    // A window of yours on the TV; while it is shared it beats the stream and the party.
    private readonly TvWindow window;
    // Browser commands run one after another in the order they arrived (start before join, and so on).
    private Task managedChain = Task.CompletedTask;
    private Task streamChain = Task.CompletedTask;
    private string? startError;
    private readonly System.Windows.Forms.Timer guardTimer = new();
    private readonly System.Threading.Timer pageTimer;
    private readonly int parentPid;
    private Process? parent;
    private GpuCapture? capture;
    private long adapterLuid;
    private string? lastError;
    private bool closing;
    private string? profileDir;
    private volatile string managedState = "off";
    private volatile string managedActivity = "";
    private volatile string? managedError;
    private volatile string roomUrl = "";
    private volatile string streamState = "off";
    private volatile string streamActivity = "";
    private volatile string? streamError;
    // The stream page has the video stretched (and the crop measured) since it was last opened or popped back in.
    // Until then the TV shows nothing from it, so the site's own page never lands on the TV.
    private volatile bool streamClean;
    private IntPtr failedCaptureWindow;
    private volatile CacheClearStatus cacheClear = new();
    // Last spatial audio from the plugin, kept to give the party its sound back when the stream stops.
    private string? audioGain;
    private string? audioPan;

    public HostForm(string[] args)
    {
        // The plugin passes the game's process id; the helper (and its Brave) go away with the game.
        parentPid = args.Length >= 2 && args[0] == "--parent" && int.TryParse(args[1], out var pid) ? pid : 0;
        window = new TvWindow(parentPid);
        player = new RoomPlayer(managed);
        streamSource = twitch;
        stream = new ManagedBrowser(on => streamSource.TheaterScript(on), waitForAdBlock: false);
        partySync = new PartySync(link, stream, () => roomUrl, () => streamSource == link && streamState is "starting" or "ready" ? linkTarget : "");

        pipe = new PipeServer(this);
        pageTimer = new System.Threading.Timer(_ =>
        {
            _ = managed.RefreshCropAsync();
            _ = stream.RefreshCropAsync();
            _ = RefreshStreamAsync();
        }, null, 1000, 1000);

        Text = "Matinee Host";
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(1, 1);
        ShowInTaskbar = false;
        Location = new Point(-32000, -32000);

        guardTimer.Interval = 100;
        guardTimer.Tick += (_, _) => GuardTick();

        Load += (_, _) => Start();
        FormClosing += (_, e) =>
        {
            if (!closing && e.CloseReason == CloseReason.UserClosing)
                e.Cancel = true;
        };
    }

    private void Start()
    {
        try
        {
            pipe.Start();
            guardTimer.Start();
            WatchParent();
        }
        catch (Exception ex)
        {
            lastError = ex.Message;
        }
    }

    private void WatchParent()
    {
        if (parentPid == 0)
            return;

        try
        {
            parent = Process.GetProcessById(parentPid);
            parent.Exited += (_, _) => BeginInvoke(Quit);
            parent.EnableRaisingEvents = true;
        }
        catch (ArgumentException)
        {
            // the game is already gone
            Quit();
        }
        catch (Exception)
        {
            // Not allowed to watch the game process (e.g. it runs elevated); the plugin still stops us on unload.
        }
    }

    private void Quit()
    {
        closing = true;
        Close();
    }

    public void ApplyCommand(HostCommand command)
    {
        if (ManagedOps.IsManaged(command.Op))
        {
            RunManaged(command);
            return;
        }

        if (command.Op == "quit")
            Quit();
    }

    public HostStatus BuildStatus()
    {
        var state = managedState;
        var error = managedError;
        if (state is "ready" or "busy" && !managed.IsRunning)
        {
            state = "error";
            error = $"{managed.Browser?.Name ?? "The browser"} was closed. Start or join the party again.";
        }

        var source = streamSource;
        var watching = stream.IsRunning;
        var shownStream = stream.Shown;
        var sourceState = streamState;
        var sourceError = streamError;
        if (sourceState == "ready" && !watching)
        {
            sourceState = "error";
            sourceError = $"{stream.Browser?.Name ?? "The browser"} was closed. {(source.Kind == StreamKinds.Link ? "Open the link again." : "Start the channel again.")}";
        }

        var streamStatus = new StreamStatus
        {
            State = sourceState,
            Kind = source.Kind,
            Activity = streamActivity,
            Error = sourceError,
            Hwnd = stream.Hwnd.ToInt64(),
            Shown = shownStream,
        };
        source.Fill(streamStatus, watching, shownStream);

        var playback = managed.IsRunning ? player.Status : null;
        var sample = playback != null && PlaybackStatus.IsW2gSample(playback.VideoId, playback.Title, playback.Author);
        var gpu = capture;
        var capturing = gpu != null && gpu.Window != IntPtr.Zero;
        return new HostStatus
        {
            Alive = true,
            Exe = ExePath,
            ExeStamp = ExeStamp,
            Width = capturing ? IpcConstants.MaxWidth : 0,
            Height = capturing ? IpcConstants.MaxHeight : 0,
            Fps = capturing ? gpu!.Fps : 0,
            ArrivedFps = capturing ? gpu!.ArrivedFps : 0,
            SkippedFps = capturing ? gpu!.SkippedFps : 0,
            Generation = gpu?.Frames ?? 0,
            Capture = gpu == null ? "" : $"{gpu.AdapterName} (in {gpu.Arrived}, skipped {gpu.Skipped})",
            SharedTexture = capturing ? gpu!.SharedName : "",
            Error = lastError ?? gpu?.LastError,
            Managed = new ManagedBrowserStatus
            {
                State = state,
                Activity = managedActivity,
                Browser = managed.IsRunning ? managed.Browser?.Name ?? "" : "",
                Error = error ?? player.Error,
                RoomUrl = roomUrl,
                Hwnd = managed.Hwnd.ToInt64(),
                Shown = managed.Shown,
                Playback = sample ? null : playback,
                SampleVideo = sample,
            },
            Window = window.Status,
            Stream = streamStatus,
            Sync = partySync.Status(),
            CacheClear = cacheClear,
        };
    }

    private void RunManaged(HostCommand command)
    {
        // Window moves are instant and must not wait behind a slow page script.
        switch (command.Op)
        {
            case ManagedOps.Show when command.Arg == ManagedOps.StreamTarget:
                streamClean = false;
                stream.Show();
                SyncCapture();
                return;
            case ManagedOps.Hide when command.Arg == ManagedOps.StreamTarget:
                stream.Park();
                _ = Task.Run(CleanStreamAsync);
                return;
            case ManagedOps.Show:
                managed.Show();
                return;
            case ManagedOps.Hide:
                managed.Park();
                return;
            case ManagedOps.Audio:
                audioGain = command.Arg;
                audioPan = command.Arg2;
                ApplyAudio();
                return;
            case ManagedOps.Twitch or ManagedOps.Link or ManagedOps.StreamStop:
                // Twitch or a link takes the TV from a shared window.
                if (command.Op != ManagedOps.StreamStop)
                    StopWindow();
                RunStream(command);
                return;
            case ManagedOps.StreamControl:
                // Playback must feel instant, so it does not wait in the stream queue.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // Your button: everyone watching together does the same.
                        if (streamSource == link && await link.ControlAsync(stream, command.Arg ?? "").ConfigureAwait(false) is { } after)
                            partySync.UserAction(after.Paused, after.Position);
                    }
                    catch (Exception ex)
                    {
                        streamError = ex.Message;
                    }
                });
                return;
            case ManagedOps.Sync:
                if (command.Arg == ManagedOps.SyncRelay)
                    partySync.Configure(command.Arg2, command.Arg3);
                else if (command.Arg == ManagedOps.SyncShare)
                    partySync.ShareCurrent();
                else if (command.Arg == ManagedOps.SyncRoom)
                    partySync.SetDeveloperRoom(command.Arg2);
                return;
            case ManagedOps.ClearCache:
                _ = ClearCacheAsync(command.Arg ?? "", command.Arg2 == ManagedOps.CacheAll, command.Arg3 ?? "");
                return;
            case ManagedOps.Window:
                ShareWindow(command);
                return;
            case ManagedOps.WindowStop:
                StopWindow();
                return;
            case ManagedOps.WindowAct:
                window.Act(command.Arg);
                return;
            case ManagedOps.Control:
                // Playback must feel instant, so it does not queue behind room/name scripts.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await player.CommandAsync(command.Arg ?? "").ConfigureAwait(false);
                        managedError = null;
                    }
                    catch (Exception ex)
                    {
                        managedError = ex.Message;
                    }
                });
                return;
        }

        // Called on the UI thread in arrival order, so chaining keeps that order.
        managedChain = managedChain.ContinueWith(async _ =>
        {
            try
            {
                managedError = null;
                await ExecuteManagedAsync(command).ConfigureAwait(false);
                if (managedState != "off")
                    managedState = managed.IsRunning ? "ready" : "error";
            }
            catch (Exception ex)
            {
                managedError = ex.Message;
                managedState = managed.IsRunning ? "ready" : "error";
            }
            finally
            {
                managedActivity = "";
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    private async Task ExecuteManagedAsync(HostCommand command)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = cts.Token;
        switch (command.Op)
        {
            case ManagedOps.Start:
                profileDir = string.IsNullOrWhiteSpace(command.Arg) ? profileDir : command.Arg;
                if (long.TryParse(command.Arg2, out var luid))
                    adapterLuid = luid;
                var browser = Browsers.ById(command.Arg3) ?? Browsers.Brave;
                if (!managed.IsRunning || managed.Browser != browser)
                {
                    if (profileDir == null)
                        throw new InvalidOperationException("No browser profile folder was given.");

                    managedState = "starting";
                    managedActivity = $"Starting {browser.Name}";
                    try
                    {
                        // Both at once, so a new party isn't slower for it. Without the TV's browser there is still a room.
                        var tv = string.IsNullOrWhiteSpace(command.Arg4) ? Task.CompletedTask : player.StartAsync(command.Arg4, browser, a => managedActivity = a, ct);
                        await managed.StartAsync(profileDir, browser, a => managedActivity = a, ct).ConfigureAwait(false);
                        await W2g.PrepareAsync(managed.Page, ct).ConfigureAwait(false);
                        await tv.ConfigureAwait(false);
                        startError = null;
                    }
                    catch (Exception ex)
                    {
                        // Shown instead of the "not running" of the commands queued behind this start.
                        startError = ex.Message;
                        throw;
                    }
                }

                Invoke(SyncCapture);
                return;

            case ManagedOps.Stop:
                player.Stop();
                managed.Stop();
                Invoke(SyncCapture);
                managedState = "off";
                roomUrl = "";
                return;

            case ManagedOps.Create:
                RequireRunning("Creating a w2g room");
                roomUrl = await W2g.CreateRoomAsync(managed.Page, ct).ConfigureAwait(false);
                return;

            case ManagedOps.Join:
                RequireRunning("Joining the w2g room");
                roomUrl = await W2g.JoinAsync(managed.Page, command.Arg ?? "", command.Arg2, ct).ConfigureAwait(false);
                return;

            case ManagedOps.Name:
                RequireRunning("Setting your w2g name");
                await W2g.SetNameAsync(managed.Page, command.Arg ?? "", ct).ConfigureAwait(false);
                return;

            case ManagedOps.Play:
                RequireRunning("Starting the video");
                await W2g.PlayAsync(managed.Page, command.Arg ?? "", ct).ConfigureAwait(false);
                return;
        }
    }

    /// <summary>
    /// What is on the TV: a shared window, else the stream, else the party. Zero while the TV is blank (nothing on,
    /// or the stream popped out or not stretched yet, which would show Twitch's page). The crop is what to show of
    /// it; fit scales it (a window of any size) instead of copying it 1:1 (a browser sized for the TV).
    /// </summary>
    private IntPtr OnTv(out CropRect? crop, out bool fit)
    {
        fit = false;
        crop = null;
        if (window.Active)
        {
            fit = true;
            crop = window.Crop;
            return window.Hwnd;
        }

        if (stream.IsRunning)
        {
            crop = stream.Crop;
            return stream.Shown || !streamClean ? IntPtr.Zero : stream.Hwnd;
        }

        if (managed.IsRunning && player.OnTv is { } tv)
        {
            crop = tv.Crop;
            return tv.Hwnd;
        }

        crop = managed.Crop;
        return managed.IsRunning ? managed.Hwnd : IntPtr.Zero;
    }

    /// <summary>Points the GPU capture at what is on the TV (starts, retargets or stops it). UI thread.</summary>
    private void SyncCapture()
    {
        var source = OnTv(out _, out _);
        if (source == IntPtr.Zero)
        {
            if (capture is { } idle && idle.Window != IntPtr.Zero)
                idle.Stop();
            return;
        }

        // A failed start is not retried on every tick.
        if (capture?.Window == source || failedCaptureWindow == source)
            return;

        try
        {
            failedCaptureWindow = source;
            capture ??= new GpuCapture(adapterLuid);
            capture.Start(source);
            var app = source == window.Hwnd ? "the shared window" : (stream.IsRunning ? stream.Browser : managed.Browser)?.Name ?? "the browser";
            lastError = capture.AdapterMatched
                ? null
                : $"Could not find the game's graphics card, so the screen may stay black. Check that FFXIV and {app} use the same GPU.";
            failedCaptureWindow = IntPtr.Zero;
        }
        catch (Exception ex)
        {
            lastError = $"GPU capture failed: {ex.Message}";
        }
    }

    /// <summary>Puts one of your windows on the TV (Twitch or a link closes; the party carries on, muted).</summary>
    private void ShareWindow(HostCommand command)
    {
        if (long.TryParse(command.Arg4, out var luid))
            adapterLuid = luid;
        if (stream.IsRunning)
            RunStream(HostCommand.Managed(ManagedOps.StreamStop));

        try
        {
            window.Start(
                long.TryParse(command.Arg, out var hwnd) ? (IntPtr)hwnd : IntPtr.Zero,
                long.TryParse(command.Arg3, out var game) ? (IntPtr)game : IntPtr.Zero);
        }
        catch (Exception ex)
        {
            window.Stop();
            window.Fail(ex.Message);
        }

        ApplyAudio();
        SyncCapture();
    }

    /// <summary>Takes the window off the TV; the TV goes back to the party.</summary>
    private void StopWindow()
    {
        if (window.Hwnd == IntPtr.Zero && window.Status.State == "off")
            return;
        window.Stop();
        ApplyAudio();
        SyncCapture();
    }

    /// <summary>The plugin's spatial audio goes to what is on the TV; the party stays silent under a stream or a window.</summary>
    private void ApplyAudio()
    {
        var gain = audioGain ?? "1";
        var pan = audioPan ?? "0";
        if (double.TryParse(gain, NumberStyles.Float, CultureInfo.InvariantCulture, out var g) && double.IsFinite(g)
            && double.TryParse(pan, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) && double.IsFinite(p))
        {
            player.SetGain(stream.IsRunning || window.Active ? 0 : g);
            twitch.SetAudio(g, p);
            link.SetAudio(g, p);
        }
    }

    private void RunStream(HostCommand command)
    {
        // Its own queue: a stream never waits behind party scripts, nor the other way round.
        streamChain = streamChain.ContinueWith(async _ =>
        {
            try
            {
                streamError = null;
                await ExecuteStreamAsync(command).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                streamError = ex.Message;
                streamState = stream.IsRunning ? "ready" : "error";
            }
            finally
            {
                streamActivity = "";
                ApplyAudio();
                BeginInvoke(SyncCapture);
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    private async Task ExecuteStreamAsync(HostCommand command)
    {
        if (command.Op == ManagedOps.StreamStop)
        {
            partySync.Detach();
            linkTarget = "";
            twitch.Reset();
            link.Reset();
            stream.Stop();
            streamState = "off";
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = cts.Token;
        var isLink = command.Op == ManagedOps.Link;
        string target, opening;
        if (isLink)
        {
            var page = VideoLink.Parse(command.Arg) ?? throw new InvalidOperationException("That isn't a link to a web page.");
            target = page.AbsoluteUri;
            opening = $"Opening {VideoLink.Site(page)}";
        }
        else
        {
            target = TwitchChannel.Parse(command.Arg) ?? throw new InvalidOperationException($"\"{command.Arg}\" is not a Twitch channel.");
            opening = $"Opening {target} on Twitch";
        }

        if (string.IsNullOrWhiteSpace(command.Arg2))
            throw new InvalidOperationException("No browser profile folder was given.");
        if (long.TryParse(command.Arg4, out var luid))
            adapterLuid = luid;

        var browser = Browsers.ById(command.Arg3) ?? Browsers.Brave;
        IStreamSource source = isLink ? link : twitch;
        streamState = "starting";
        // The TV stays blank from here until the new page is clean.
        streamClean = false;
        if (streamSource != source)
        {
            streamSource.Reset();
            streamSource = source;
        }

        // Watching together: join a friend's session before the page loads; anything else leaves (or ends) it.
        var mode = isLink ? command.Arg5 ?? "" : "";
        linkTarget = isLink ? target : "";
        if (mode.StartsWith(ManagedOps.LinkJoin, StringComparison.Ordinal))
            partySync.Join(mode[ManagedOps.LinkJoin.Length..], target);
        else
            partySync.Detach();

        // Each source keeps its own profile (a site's sign-in and age check stay apart from Twitch's).
        if (!stream.IsRunning || stream.Browser != browser || stream.ProfileDir != command.Arg2)
        {
            streamActivity = $"Starting {browser.Name}";
            source.Reset();
            stream.WaitForAdBlock = isLink;
            await stream.StartAsync(command.Arg2, browser, a => streamActivity = a, ct).ConfigureAwait(false);
        }

        streamActivity = opening;
        if (isLink)
            await link.OpenAsync(stream.Page, target, ct).ConfigureAwait(false);
        else
            await twitch.OpenAsync(stream.Page, target, ct).ConfigureAwait(false);
        await CleanStreamAsync().ConfigureAwait(false);
        // Shared before it says ready, so the plugin's notice already knows it's for everyone.
        if (mode == ManagedOps.LinkShare)
            partySync.StartSharing(target);
        streamState = "ready";
    }

    // Every second: read the stream page, then keep it with the party's if watching together.
    private async Task RefreshStreamAsync()
    {
        try
        {
            await streamSource.RefreshAsync(stream).ConfigureAwait(false);
            await partySync.TickAsync().ConfigureAwait(false);
        }
        catch
        {
            // next second
        }
    }

    /// <summary>
    /// Stretches the stream's video and measures the crop right away (instead of on the next timer round), then
    /// lets the TV show the stream again.
    /// </summary>
    private async Task CleanStreamAsync()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline && stream.IsRunning && !stream.Shown)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                if (stream.OpenPage is { } page
                    && await page.EvalAsync(streamSource.ReadyScript, cts.Token).ConfigureAwait(false) is { ValueKind: System.Text.Json.JsonValueKind.True })
                {
                    await stream.RefreshCropAsync().ConfigureAwait(false);
                    break;
                }
            }
            catch
            {
                // navigating; try again
            }

            await Task.Delay(200).ConfigureAwait(false);
        }

        // On a timeout the timer's theater pass takes over within a second.
        if (!stream.Shown)
            streamClean = true;
    }

    /// <summary>
    /// Runs in each browser's own queue, so a profile is never emptied while its browser is starting. A failure is
    /// reported on its own: it says nothing about the party or the stream. UI thread.
    /// </summary>
    private async Task ClearCacheAsync(string root, bool all, string request)
    {
        var party = managedChain.ContinueWith(
            _ => Clear(async () =>
            {
                await managed.ClearCacheAsync(BrowserProfiles.Existing(root, BrowserProfiles.Party), CancellationToken.None).ConfigureAwait(false);
                await player.ClearCacheAsync(BrowserProfiles.Existing(root, BrowserProfiles.Player), CancellationToken.None).ConfigureAwait(false);
            }),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        managedChain = party;

        var streams = Task.FromResult<string?>(null);
        if (all)
        {
            streams = streamChain.ContinueWith(
                _ => Clear(() => stream.ClearCacheAsync(BrowserProfiles.Existing(root, BrowserProfiles.Twitch).Concat(BrowserProfiles.Existing(root, BrowserProfiles.Link)), CancellationToken.None)),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            streamChain = streams;
        }

        var errors = await Task.WhenAll(party, streams).ConfigureAwait(false);
        cacheClear = new CacheClearStatus { Request = request, Error = errors.FirstOrDefault(e => e != null) };

        static async Task<string?> Clear(Func<Task> clear)
        {
            try
            {
                await clear().ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex is OperationCanceledException ? "The browser didn't answer." : ex.Message;
            }
        }
    }

    private void RequireRunning(string activity)
    {
        if (!managed.IsRunning)
            throw new InvalidOperationException(startError ?? $"{managed.Browser?.Name ?? "The browser"} is not running. Start or join the party again.");
        managedState = "busy";
        managedActivity = activity;
    }

    private void GuardTick()
    {
        // Keep the browsers off-screen and un-minimised so they never stop rendering.
        managed.Guard();
        player.Guard();
        stream.Guard();
        var shared = window.Active;
        window.Guard(capture);
        if (shared && !window.Active)
            ApplyAudio();

        // Follow the TV: a window that closes, or a stream that ends or whose browser is closed, hands it back.
        SyncCapture();
        if (capture is { } gpu)
        {
            OnTv(out var crop, out var fit);
            gpu.Crop = crop;
            gpu.Fit = fit;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            guardTimer.Stop();
            guardTimer.Dispose();
            pageTimer.Dispose();
            partySync.Dispose();
            parent?.Dispose();
            player.Dispose();
            capture?.Dispose();
            twitch.Dispose();
            link.Dispose();
            stream.Dispose();
            managed.Dispose();
            pipe.Dispose();
        }

        base.Dispose(disposing);
    }
}
