using System.Globalization;
using ViewInFFXIV.Shared;

namespace ViewInFFXIV.Host;

/// <summary>
/// Plays the party's YouTube video on the TV, in its own ordinary browser on <see cref="PlayerPage"/>, and keeps it
/// where the w2g room is. The room (in the party's browser) says what plays, from where, and whether it is paused;
/// your play, pause and seek go to the room, which tells everyone, whatever they watch it with. Subtitles and volume
/// are your own.
/// </summary>
internal sealed class RoomPlayer : IDisposable
{
    private static readonly TimeSpan Beat = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RestartAfter = TimeSpan.FromSeconds(15);
    // Room for the player to act on the last correction before judging again.
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SeekSettle = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan OpenSettle = TimeSpan.FromSeconds(5);
    // The player isn't doing what it is told: load the video afresh.
    private static readonly TimeSpan StuckAfter = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan FitEvery = TimeSpan.FromSeconds(1);
    private const double SeekOver = 1;
    // The room browser's own copy of the video reports its end itself; it never gets further than a minute in.
    private const double RoomSeesEndWithin = 60;

    private readonly ManagedBrowser room;
    private readonly ManagedBrowser tv = new(on => "false", waitForAdBlock: true);
    private readonly PlayerPage page = new();
    private readonly CancellationTokenSource stop = new();
    // One at a time: starting, stopping and emptying the cache of the TV's browser.
    private readonly SemaphoreSlim lifecycle = new(1, 1);

    // Quick presses reach the room in the order they were made.
    private readonly SemaphoreSlim acting = new(1, 1);

    private (string Profile, BrowserInfo Browser)? wanted;
    private DateTime restartUtc;
    private string? startError;

    private volatile RoomVideo? video;
    private string opened = "";
    private int openedOn;
    private string endedVideo = "";
    private DateTime settledUtc;
    private DateTime workingUtc;
    private DateTime fitUtc;

    private int volume = 100;
    private double gain = 1;
    private (int Connection, int Volume) sentVolume;
    private bool? subtitles;
    private (int Connection, bool? On) sentSubtitles;

    public RoomPlayer(ManagedBrowser room)
    {
        this.room = room;
        _ = Task.Run(RunAsync);
    }

    /// <summary>The TV's browser, while the room plays a YouTube video (else the room's own page goes on the TV).</summary>
    public ManagedBrowser? OnTv => video is { Id.Length: > 0 } && tv.IsRunning ? tv : null;

    public PlaybackStatus? Status { get; private set; }

    /// <summary>Why the video isn't on the TV, if the TV's browser would not start.</summary>
    public string? Error => video is { Id.Length: > 0 } && !tv.IsRunning ? startError : null;

    public async Task StartAsync(string profile, BrowserInfo browser, Action<string> progress, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            wanted = (profile, browser);
            await StartTvAsync(progress, ct).ConfigureAwait(false);
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public void Stop()
    {
        lifecycle.Wait();
        try
        {
            wanted = null;
            video = null;
            Status = null;
            startError = null;
            tv.Stop();
        }
        finally
        {
            lifecycle.Release();
        }
    }

    /// <summary>Keeps the TV's window parked; UI thread.</summary>
    public void Guard() => tv.Guard();

    /// <summary>
    /// Empties the cache of the TV's browser profiles. An ordinary browser can't do that while it runs, so it closes
    /// for a moment; the video comes back where the room is.
    /// </summary>
    public async Task ClearCacheAsync(IEnumerable<string> profiles, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            tv.Stop();
            foreach (var profile in profiles)
                BrowserProfiles.ClearCache(profile);
        }
        finally
        {
            if (wanted != null)
                await StartTvAsync(_ => { }, ct).ConfigureAwait(false);
            lifecycle.Release();
        }
    }

    /// <summary>The TV's volume factor (0..1), on top of your own volume.</summary>
    public void SetGain(double value) => gain = Math.Clamp(value, 0, 1);

    /// <summary>Carries out a <see cref="PlaybackCommands"/> argument.</summary>
    public async Task CommandAsync(string command)
    {
        var colon = command.IndexOf(':');
        var verb = colon < 0 ? command : command[..colon];
        var value = colon < 0 ? "" : command[(colon + 1)..];
        switch (verb)
        {
            case "volume":
                volume = Math.Clamp((int)Parse(value), 0, 100);
                return;
            case "cc":
                subtitles = value == "on";
                return;
        }

        var action = verb switch
        {
            "toggle" => video is { Playing: true } ? RoomAction.Pause : RoomAction.Play,
            "play" => RoomAction.Play,
            "pause" => RoomAction.Pause,
            "seek" => RoomAction.Seek,
            "skip" => RoomAction.Skip,
            _ => throw new InvalidOperationException($"Unknown playback command '{verb}'."),
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var length = page.Report is { Duration: > 0, Live: false } report && report.Id == video?.Id ? report.Duration : 0;
        await acting.WaitAsync(cts.Token).ConfigureAwait(false);
        try
        {
            await W2g.ActAsync(room.Page, action, value.Length > 0 ? Parse(value) : 0, length, cts.Token).ConfigureAwait(false);
        }
        finally
        {
            acting.Release();
        }

        settledUtc = DateTime.MinValue;
    }

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(Beat);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                await TickAsync(cts.Token).ConfigureAwait(false);
            }
            catch (Exception) when (!stop.IsCancellationRequested)
            {
                // the room page is navigating or busy; try again next beat
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (wanted == null || !room.IsRunning || room.OpenPage is not { } roomPage)
        {
            video = null;
            Status = null;
            return;
        }

        var now = await W2g.ReadVideoAsync(roomPage, ct).ConfigureAwait(false);
        video = now;
        RestartIfGone();

        var report = page.Report;
        // Not on every report: the page needs a moment to lay itself out in the new size.
        if (report != null && DateTime.UtcNow >= fitUtc)
        {
            fitUtc = DateTime.UtcNow + FitEvery;
            tv.FitPage(report.Width, report.Height);
        }

        if (now is not { Id.Length: > 0 } || PlaybackStatus.IsW2gSample(now.Id, "", ""))
        {
            if (opened.Length > 0)
                await page.SendAsync(new { op = "close" }, ct).ConfigureAwait(false);
            opened = "";
            Status = now is { Id.Length: > 0 } ? new PlaybackStatus { VideoId = now.Id, Paused = true } : null;
            return;
        }

        var mine = report != null && report.Id == now.Id && opened == now.Key ? report : null;
        Status = Describe(now, mine);
        if (report == null)
            return;

        await SendSettingsAsync(ct).ConfigureAwait(false);
        await FollowAsync(now, mine, ct).ConfigureAwait(false);
    }

    /// <summary>One correction at a time towards what the room says.</summary>
    private async Task FollowAsync(RoomVideo now, PlayerReport? mine, CancellationToken ct)
    {
        if (mine != null && (mine.Error != 0 || !now.Playing || mine.State is 0 or 1))
            workingUtc = DateTime.UtcNow;
        if (opened != now.Key || openedOn != page.Connection || DateTime.UtcNow - workingUtc > StuckAfter)
        {
            workingUtc = DateTime.UtcNow;
            opened = now.Key;
            openedOn = page.Connection;
            endedVideo = "";
            await DoAsync(new { op = "open", id = now.Id, time = now.Position }, OpenSettle).ConfigureAwait(false);
            return;
        }

        if (mine == null || mine.Error != 0)
            return;

        var length = mine.Live ? 0 : mine.Duration;
        if (mine.State == 0 && length > 0 && now.Playing && now.Position >= length - 2)
        {
            await EndedAsync(now, length, ct).ConfigureAwait(false);
            return;
        }

        if (DateTime.UtcNow < settledUtc)
            return;

        endedVideo = "";
        if (now.Playing && mine.State is not (1 or 3))
            await DoAsync(new { op = "play" }, Settle).ConfigureAwait(false);
        else if (!now.Playing && mine.State is 1 or 3)
            await DoAsync(new { op = "pause" }, Settle).ConfigureAwait(false);
        else if (Math.Abs(mine.Rate - now.Speed) > 0.01)
            await DoAsync(new { op = "rate", rate = now.Speed }, Settle).ConfigureAwait(false);
        else if (length > 0 && !now.Live && Math.Abs(mine.Now - Math.Min(now.Position, length)) > SeekOver)
            await DoAsync(new { op = "seek", time = Math.Min(now.Position, length) }, SeekSettle).ConfigureAwait(false);

        async Task DoAsync(object command, TimeSpan settle)
        {
            settledUtc = DateTime.UtcNow + settle;
            await page.SendAsync(command, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Once per video end: repeats it, or lets w2g go on to the next one in its own playlist.</summary>
    private async Task EndedAsync(RoomVideo now, double length, CancellationToken ct)
    {
        if (endedVideo == now.Key)
            return;
        endedVideo = now.Key;
        if (now.Loop && now.CanUpdate)
            await W2g.ActAsync(room.Page, RoomAction.Seek, 0, length, ct).ConfigureAwait(false);
        else if (!now.Loop && length > RoomSeesEndWithin)
            await W2g.SayEndedAsync(room.Page, ct).ConfigureAwait(false);
    }

    private async Task SendSettingsAsync(CancellationToken ct)
    {
        var loudness = (page.Connection, (int)Math.Round(volume * gain));
        if (sentVolume != loudness)
        {
            sentVolume = loudness;
            await page.SendAsync(new { op = "volume", volume = loudness.Item2 }, ct).ConfigureAwait(false);
        }

        if (subtitles is { } on && sentSubtitles != (page.Connection, on))
        {
            sentSubtitles = (page.Connection, on);
            await page.SendAsync(new { op = "subtitles", on }, ct).ConfigureAwait(false);
        }
    }

    private PlaybackStatus Describe(RoomVideo now, PlayerReport? mine)
    {
        var length = mine is { Live: false } ? mine.Duration : 0;
        return new PlaybackStatus
        {
            VideoId = now.Id,
            Title = mine?.Title ?? "",
            Author = mine?.Author ?? "",
            Position = length > 0 ? Math.Min(now.Position, length) : now.Position,
            Duration = length,
            Paused = !now.Playing,
            Ended = mine is { State: 0 } && length > 0 && now.Position >= length - 2,
            PlayerError = mine == null ? "" : Explain(mine.Error),
            Volume = volume,
            VideoHeight = mine == null ? 0 : Height(mine.Quality),
            Subtitles = subtitles == true,
            // The list stays empty for auto-generated-only videos, so there may always be some to turn on.
            SubtitlesAvailable = true,
        };
    }

    private async Task StartTvAsync(Action<string> progress, CancellationToken ct)
    {
        if (wanted is not { } w)
            return;
        restartUtc = DateTime.UtcNow + RestartAfter;
        try
        {
            await tv.StartAsync(w.Profile, w.Browser, progress, ct, ownPage: page.Url).ConfigureAwait(false);
            startError = null;
        }
        catch (Exception ex)
        {
            tv.Stop();
            startError = ex is OperationCanceledException ? $"{w.Browser.Name} took too long to start." : ex.Message;
        }
    }

    /// <summary>The TV's browser closed or never came up: try again, now and then, without holding up the room.</summary>
    private void RestartIfGone()
    {
        if (tv.IsRunning || DateTime.UtcNow < restartUtc || !lifecycle.Wait(0))
            return;
        restartUtc = DateTime.UtcNow + RestartAfter;
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                cts.CancelAfter(TimeSpan.FromSeconds(60));
                await StartTvAsync(_ => { }, cts.Token).ConfigureAwait(false);
            }
            finally
            {
                lifecycle.Release();
            }
        });
    }

    private static string Explain(int error) => error switch
    {
        0 => "",
        2 => "this isn't a valid video.",
        5 => "the player had a problem with this video.",
        100 => "this video is unavailable: it was removed or is private.",
        101 or 150 => "the owner doesn't allow this video to play outside YouTube.",
        _ => $"this video can't be played here (error {error}).",
    };

    private static int Height(string quality) => quality switch
    {
        "highres" => 4320,
        "hd2160" => 2160,
        "hd1440" => 1440,
        "hd1080" => 1080,
        "hd720" => 720,
        "large" => 480,
        "medium" => 360,
        "small" => 240,
        "tiny" => 144,
        _ => 0,
    };

    private static double Parse(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n)
            ? n
            : throw new InvalidOperationException($"'{value}' is not a number.");

    public void Dispose()
    {
        stop.Cancel();
        tv.Dispose();
        page.Dispose();
    }
}
