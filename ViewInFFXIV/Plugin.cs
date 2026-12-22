using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ViewInFFXIV.Diagnostics;
using ViewInFFXIV.Host;
using ViewInFFXIV.Media;
using ViewInFFXIV.Shared;
using ViewInFFXIV.Windows;
using ViewInFFXIV.World;

namespace ViewInFFXIV;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/matinee";
    // Short and easy to remember; another plugin may own it already, then /matinee still works.
    private const string ShortCommandName = "/tv";
    // The old name's commands keep working.
    private static readonly string[] OldCommandNames = ["/viewin", "/viewinff"];
    private const string ChatPrefix = "Matinee";
    private const string Usage =
        "/matinee create | join <w2g link> | play <video link> | pause | resume | seek <1:23|+10> | cc [on|off] | vol <0-100> | search <words> | next | twitch <channel|out|in|stop> | link <video page link|together <link>|share|join|out|in|check|stop> | window <app|show|bigger|move|stop> | browser <auto|brave|chrome|edge> | invite | show | hide | place | screen | mode [game|ui] | remote | apply <code> | stop | bench";

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static INotificationManager Notifications { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInterop { get; private set; } = null!;

    public Configuration Configuration { get; }

    public readonly WindowSystem WindowSystem = new("ViewInFFXIV");

    /// <summary>The screen on your UI, apart from the other windows: it stays with the wall screen's hide rules.</summary>
    private readonly WindowSystem screenWindows = new("ViewInFFXIVScreen");

    public HostClient Host { get; }

    public ScreenPlacement Placement { get; } = new();

    public ScreenRenderer Renderer { get; }

    public HighPerformance HighPerformance { get; }
    public CacheCleaner CacheCleaner { get; }

    public TwitchStream Twitch { get; }

    /// <summary>The video on any web page, on your TV only.</summary>
    public LinkVideo Link { get; }

    public WindowShare WindowShare { get; }

    public Benchmark Benchmark { get; }

    public WatchQueue Queue { get; }

    public ThumbnailCache Thumbnails { get; }

    public SpatialAudio Audio { get; }

    public NamePlateHider NamePlates { get; }

    public Playability Playability { get; } = new();

    public RenderTrace RenderTrace { get; } = new();

    public bool MainWindowOpen => mainWindow.IsOpen;

    /// <summary>The screen is on your UI and shown.</summary>
    public bool UiScreenShown => Configuration.ScreenMode == ScreenMode.OnUi && Configuration.UiScreenShown;

    internal UiScreenWindow UiScreen { get; }

    /// <summary>The house you are in (0 outside houses), as of this framework tick.</summary>
    public ulong CurrentHouse => lastHouse;

    private readonly MainWindow mainWindow;
    private readonly RemoteWindow remote;
    private readonly object videoLock = new();
    private SharedVideo? video;
    private uint lastTerritoryType;
    private ulong lastHouse;
    private bool shortCommand;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        if (Configuration.Version < 3)
            PlacementPresets.MigrateFromV2(Configuration);
        Configuration.Version = 5;
        Configuration.SavedPlacements ??= [];

        lastTerritoryType = ClientState.TerritoryType;
        lastHouse = HouseLocator.Current();
        if (lastTerritoryType != 0)
            PlacementPresets.LoadActivePreset(Configuration, lastTerritoryType, lastHouse);

        Host = new HostClient(Log, PluginInterface.AssemblyLocation.DirectoryName ?? AppContext.BaseDirectory, PluginInterface.GetPluginConfigDirectory());

        Renderer = new ScreenRenderer(Configuration, ClientState, GameGui);
        Renderer.Initialize(PluginInterface, Log);

        HighPerformance = new HighPerformance(this);
        CacheCleaner = new CacheCleaner(this);
        Twitch = new TwitchStream(this);
        Link = new LinkVideo(this);
        WindowShare = new WindowShare(this);
        Benchmark = new Benchmark(this);
        Queue = new WatchQueue(this);
        Thumbnails = new ThumbnailCache(TextureProvider, Log);
        Audio = new SpatialAudio(this);
        NamePlates = new NamePlateHider(Configuration, GameGui, Log);

        mainWindow = new MainWindow(this);
        WindowSystem.AddWindow(mainWindow);
        remote = new RemoteWindow(this);
        WindowSystem.AddWindow(remote);
        UiScreen = new UiScreenWindow(this);
        screenWindows.AddWindow(UiScreen);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand) { HelpMessage = $"Open Matinee. {Usage}" });
        shortCommand = CommandManager.AddHandler(ShortCommandName, new CommandInfo(OnCommand) { HelpMessage = "Same as /matinee." });
        foreach (var old in OldCommandNames)
            CommandManager.AddHandler(old, new CommandInfo(OnCommand) { HelpMessage = "Same as /matinee.", ShowInHelp = false });

        PluginInterface.UiBuilder.Draw += Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleMainUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        Framework.Update += OnFramework;

        ApplyUiHidePolicy();
        Log.Information("Matinee loaded. Use {Command} to open it.", CommandName);
    }

    /// <summary>The video to show on the wall, the UI picture and the preview: null (blank) until there is one.</summary>
    public ImTextureID? Picture => ShowsVideo ? video?.Handle : null;

    /// <summary>
    /// A shared window, Twitch or a video link (its video or its own card) while one is on; otherwise the party once its
    /// room holds a video.
    /// </summary>
    private bool ShowsVideo => WindowShare.Active || (Twitch.Active ? !Twitch.Starting : Link.Active ? !Link.Starting : HighPerformance.ShowsVideo);

    /// <summary>Something is on the TV the remote can control: a party room, Twitch, a video link, or a window.</summary>
    public bool Watching => WindowShare.Active || Twitch.Active || Link.Active || (HighPerformance.Active && HighPerformance.Status.RoomUrl.Length > 0);

    /// <summary>The video texture shared by the helper, on the game's GPU (created on first use).</summary>
    public SharedVideo Video
    {
        get
        {
            lock (videoLock)
                return video ??= new SharedVideo(PluginInterface.UiBuilder.DeviceHandle, Log);
        }
    }

    public void Dispose()
    {
        Framework.Update -= OnFramework;
        NamePlates.Dispose();
        PluginInterface.UiBuilder.Draw -= Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleMainUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        WindowSystem.RemoveAllWindows();
        screenWindows.RemoveAllWindows();
        mainWindow.Dispose();
        Thumbnails.Dispose();
        RenderTrace.Dispose();
        Renderer.Dispose();
        Benchmark.Dispose();
        Host.Dispose();
        video?.Dispose();
        CommandManager.RemoveHandler(CommandName);
        if (shortCommand)
            CommandManager.RemoveHandler(ShortCommandName);
        foreach (var old in OldCommandNames)
            CommandManager.RemoveHandler(old);
    }

    public void ToggleMainUi() => mainWindow.Toggle();

    public void OpenScreenUi() => mainWindow.Open(MainWindow.Tab.Screen);

    /// <summary>Shows or hides the mini remote (it only appears during a party).</summary>
    public void ToggleRemote()
    {
        Configuration.RemoteShown = !Configuration.RemoteShown;
        Configuration.Save();
        if (Configuration.RemoteShown && !Watching)
            Notify.Info("The remote shows while something is on the TV");
    }

    /// <summary>Moves the TV between the wall (in game) and your UI.</summary>
    public void SetScreenMode(ScreenMode mode)
    {
        Configuration.ScreenMode = mode;
        if (mode == ScreenMode.OnUi)
            Configuration.UiScreenShown = true;
        Configuration.Save();
    }

    internal void ApplyUiHidePolicy()
    {
        PluginInterface.UiBuilder.DisableAutomaticUiHide = Configuration.KeepScreenWhenUiHidden;
    }

    /// <summary>Applies a VIF1 placement code as the "Imported" spot of its zone. Returns false if it is not one.</summary>
    public bool ApplyShareCode(string raw)
    {
        var shared = new Configuration();
        if (!ScreenShareCode.TryImport(raw, shared, out var sharedHouse, out var error))
        {
            Notify.Error("Couldn't use that screen spot", error);
            return false;
        }

        if (!PlacementPresets.ImportShared(Configuration, shared, sharedHouse, ClientState.TerritoryType, CurrentHouse))
        {
            Notify.Error("Couldn't save the screen spot", $"That zone already has {PlacementPresets.MaxPresetsPerTerritory} saved spots; delete one under Screen first.");
            return false;
        }

        Configuration.Save();
        var here = ClientState.TerritoryType == shared.ScreenTerritory && (sharedHouse == 0 || sharedHouse == CurrentHouse);
        if (Configuration.ScreenMode == ScreenMode.OnUi)
            Notify.Info("Got your friend's screen spot", "Your screen is on your UI; switch to In game under Screen to see it on their wall.");
        else if (here)
            Notify.Success("Screen placed where your friend has it");
        else if (sharedHouse != 0)
            Notify.Info("Got your friend's screen spot", $"It appears when you're in their house ({HouseLocator.Describe(sharedHouse)}).");
        else
            Notify.Info("Screen spot saved", "Pick it under Screen when you're in that zone.");
        return true;
    }

    private void OnFramework(IFramework framework)
    {
        // The house id arrives a moment after the zone during loading; either change re-picks the spot.
        var territory = ClientState.TerritoryType;
        var house = HouseLocator.Current();
        if (territory != lastTerritoryType || house != lastHouse)
        {
            if (PlacementPresets.IsDirty(Configuration, lastTerritoryType, lastHouse))
                Notify.Warning("Screen changes not saved", "You moved the screen but didn't save the spot, so it's back where it was saved.");
            PlacementPresets.OnTerritoryChanged(Configuration, lastTerritoryType, lastHouse, territory, house);
            lastTerritoryType = territory;
            lastHouse = house;
            Configuration.Save();
        }

        Host.Tick();
        HighPerformance.Tick();
        CacheCleaner.Tick();
        Twitch.Tick();
        Link.Tick();
        WindowShare.Tick();
        Queue.Tick(HighPerformance.Playback);
        Audio.Tick();
        NamePlates.Tick(Renderer.WillDraw && Picture != null);
        RenderTrace.Tick();
        Renderer.FrameworkTicks++;
        if (FrameInjector.Rendering)
            Renderer.FrameworkOverlaps++;
    }

    private void Draw()
    {
        RenderTrace.OnDraw();
        if (HighPerformance.PendingClipboard is { } clip)
        {
            ImGui.SetClipboardText(clip);
            HighPerformance.PendingClipboard = null;
        }

        Benchmark.BeginFrame();
        if (WallRenderer.Pass.TakeProbeResult() is { } probe)
        {
            // Two lines: the report is long and the chat window wraps it badly otherwise.
            var split = probe.IndexOf(" · LIVE", StringComparison.Ordinal);
            ChatGui.Print(split > 0 ? probe[..split] : probe, ChatPrefix);
            if (split > 0)
                ChatGui.Print(probe[(split + 3)..], ChatPrefix);
        }

        // Pull the newest frame from the helper on the GPU (render thread, game's device context), but only
        // while something shows it: the wall screen in this zone, or the preview in the main window.
        var texture = Host.HelperAlive ? Host.Status.SharedTexture : "";
        var wanted = Renderer.WillDraw || UiScreenShown || mainWindow.IsOpen;
        if (wanted && !Benchmark.SkipVideo && (texture.Length > 0 || video != null))
            Video.Update(texture);
        Benchmark.VideoDone();

        remote.IsOpen = Configuration.RemoteShown && Watching;
        if (!ShouldHidePluginWindows())
            WindowSystem.Draw();
        UiScreen.IsOpen = UiScreenShown;
        screenWindows.Draw();

        if (Benchmark.SkipRender)
            Renderer.Hide();
        else
            Renderer.Draw(Picture, IsGameUiHidden());
        Benchmark.EndFrame();
    }

    private bool ShouldHidePluginWindows() => Configuration.KeepScreenWhenUiHidden && IsGameUiHidden();

    private static bool IsGameUiHidden() =>
        GameGui.GameUiHidden || ClientState.IsGPosing || PluginInterface.UiBuilder.CutsceneActive;

    private void SetBrowser(string id)
    {
        if (id != Browsers.Auto && Browsers.ById(id) is null)
        {
            ChatGui.Print($"Usage: /matinee browser auto | {string.Join(" | ", Browsers.All.Select(b => b.Id))}", ChatPrefix);
            return;
        }

        if (id != Browsers.Auto && Browsers.Find(Browsers.ById(id)!) == null)
        {
            ChatGui.Print($"{Browsers.ById(id)!.Name} is not installed.", ChatPrefix);
            return;
        }

        Configuration.Browser = id;
        Configuration.Save();
        var browser = HighPerformance.Browser;
        Notify.Info($"Browser: {(id == Browsers.Auto ? $"automatic ({browser?.Name ?? "none installed"})" : browser?.Name)}");
        HighPerformance.SwitchBrowser();
    }

    private void OnTwitchCommand(string rest)
    {
        switch (rest.ToLowerInvariant())
        {
            case "":
                if (Twitch.Active)
                    ChatGui.Print("Usage: /matinee twitch <channel or twitch.tv link> | out | in | stop", ChatPrefix);
                else if (Configuration.TwitchRecent.Count > 0)
                    Twitch.Watch(Configuration.TwitchRecent[0]);
                else
                    ChatGui.Print("Usage: /matinee twitch <channel or twitch.tv link>", ChatPrefix);
                break;
            case "out" or "popout":
                Twitch.PopOut();
                break;
            case "in" or "popin":
                Twitch.PopIn();
                break;
            case "stop" or "off":
                if (Twitch.Active)
                    Twitch.Stop();
                break;
            default:
                Twitch.Watch(rest);
                break;
        }
    }

    private void OnLinkCommand(string rest)
    {
        // "together <link>" (or "share <link>"): open it on everyone's TV in the party.
        var space = rest.IndexOf(' ');
        if (space > 0 && rest[..space].ToLowerInvariant() is "together" or "share")
        {
            Link.Watch(rest[(space + 1)..].Trim(), together: true);
            return;
        }

        switch (rest.ToLowerInvariant())
        {
            case "":
                ChatGui.Print("Usage: /matinee link <link to a video page> | together <link> | share | join | out | in | check | stop", ChatPrefix);
                break;
            case "together" or "share":
                // The link on your TV now, for everyone.
                if (Link.Active)
                    Link.Share();
                else
                    ChatGui.Print("Put a link on the TV first, or: /matinee link together <link>", ChatPrefix);
                break;
            case "join":
                Link.JoinShared();
                break;
            case "out" or "popout":
                Link.PopOut();
                break;
            case "in" or "popin":
                Link.PopIn();
                break;
            case "check":
                // What was found on the page, in numbers only (no links): for looking into a site that misbehaves.
                if (Link.Active)
                    ChatGui.Print($"Video link: {(Link.Status.Diagnostics.Length > 0 ? Link.Status.Diagnostics : "the page is still opening")}", ChatPrefix);
                else
                    ChatGui.Print("No video link is on the TV.", ChatPrefix);
                if (Link.Sync is { State: not "off" } sync)
                    ChatGui.Print($"Watching together: {(sync.State == "on" ? $"connected, {sync.Peers} in the party" : "connecting to the relay")}{(sync.Note.Length > 0 ? " · " + sync.Note : "")}", ChatPrefix);
                break;
            case "stop" or "off":
                if (Link.Active)
                    Link.Stop();
                break;
            default:
                Link.Watch(rest);
                break;
        }
    }

    private void OnWindowCommand(string rest)
    {
        switch (rest.ToLowerInvariant())
        {
            case "":
                ChatGui.Print("Usage: /matinee window <app or part of its title> | show | bigger | move | stop. Your apps:", ChatPrefix);
                foreach (var choice in WindowShare.ListWindows())
                    ChatGui.Print(choice.Title == choice.App ? $"  {choice.App}" : $"  {choice.App}: {choice.Title}", ChatPrefix);
                break;
            case "show":
                WindowShare.ShowAgain();
                break;
            case "bigger":
                WindowShare.MakeBigger();
                break;
            case "move":
                WindowShare.MoveToOtherMonitor();
                break;
            case "stop":
                if (WindowShare.Active)
                    WindowShare.Stop();
                break;
            default:
                if (WindowShare.Find(rest) is { } found)
                    WindowShare.Share(found);
                else
                    Notify.Error($"No app called \"{rest}\"", "Type its name or part of its title; /matinee window lists your apps in chat.");
                break;
        }
    }

    private void OnCommand(string command, string args)
    {
        var trimmed = args.Trim();
        var space = trimmed.IndexOf(' ');
        var verb = (space < 0 ? trimmed : trimmed[..space]).ToLowerInvariant();
        var rest = space < 0 ? "" : trimmed[(space + 1)..].Trim();
        switch (verb)
        {
            case "":
                ToggleMainUi();
                break;
            case "start":
                HighPerformance.Start();
                break;
            case "create" or "party":
                HighPerformance.StartParty();
                break;
            case "join":
                HighPerformance.Join(rest.Length > 0 ? rest : Configuration.LastRoomUrl);
                break;
            case "play":
                if (YouTubeSearch.FindVideoId(rest) is { } videoId)
                    Queue.PlayNow(new VideoInfo { Id = videoId });
                else if (HighPerformance.FindW2gLink(rest) == null && VideoLink.Parse(rest) is { } page && !VideoLink.IsYouTube(page))
                    Link.Watch(rest); // any other site: on your TV only, never into the party's room
                else
                    HighPerformance.Play(rest);
                break;
            case "pause" or "resume" or "toggle":
                var playback = verb == "toggle" ? PlaybackCommands.Toggle : verb == "pause" ? "pause" : "play";
                if (Link.Active)
                    Link.Control(playback);
                else
                    HighPerformance.Control(playback);
                break;
            case "seek":
                if (Link.Active)
                    Link.SeekText(rest);
                else
                    HighPerformance.SeekText(rest);
                break;
            case "cc" or "subs" or "subtitles":
                HighPerformance.Subtitles(rest.ToLowerInvariant() switch { "on" => true, "off" => false, _ => null });
                break;
            case "vol" or "volume":
                if (int.TryParse(rest, out var volume) && (Link.Active || Twitch.Active))
                    Twitch.SetVolume(volume);
                else if (int.TryParse(rest, out volume))
                    HighPerformance.Volume(volume);
                else
                    ChatGui.Print("Usage: /matinee vol 0-100", ChatPrefix);
                break;
            case "invite":
                HighPerformance.CopyInvite();
                break;
            case "show":
                HighPerformance.Show();
                break;
            case "hide":
                HighPerformance.Hide();
                break;
            case "name":
                HighPerformance.SendName();
                break;
            case "place":
                if (Configuration.ScreenMode == ScreenMode.OnUi)
                    SetScreenMode(ScreenMode.InGame);
                Placement.PlaceInFront(ClientState, ObjectTable, Configuration, CurrentHouse);
                Notify.Success("Screen placed in front of you");
                break;
            case "remote":
                ToggleRemote();
                break;
            case "screen":
                OpenScreenUi();
                break;
            case "mode":
                var mode = rest.ToLowerInvariant() switch
                {
                    "game" or "world" or "wall" => ScreenMode.InGame,
                    "ui" => ScreenMode.OnUi,
                    _ => Configuration.ScreenMode == ScreenMode.InGame ? ScreenMode.OnUi : ScreenMode.InGame,
                };
                SetScreenMode(mode);
                Notify.Info(mode == ScreenMode.OnUi ? "Screen on your UI" : "Screen in game");
                break;
            case "browser":
                SetBrowser(rest.ToLowerInvariant());
                break;
            case "twitch" or "ttv":
                OnTwitchCommand(rest);
                break;
            case "window" or "win":
                OnWindowCommand(rest);
                break;
            case "link" or "url" or "web":
                OnLinkCommand(rest);
                break;
            case "search" or "yt":
                if (rest.Length == 0)
                    ChatGui.Print("Usage: /matinee search <words>", ChatPrefix);
                else
                    mainWindow.Search(rest);
                break;
            case "next":
                if (!Queue.Next())
                    Notify.Info("Up next is empty");
                break;
            case "apply":
                if (rest.Length == 0)
                    ChatGui.Print("Usage: /matinee apply VIF1.…", ChatPrefix);
                else
                    ApplyShareCode(rest);
                break;
            case "rstat":
                ChatGui.Print(Renderer.Stats(), ChatPrefix);
                if (Renderer.CameraStats() is { } camera)
                    ChatGui.Print(camera, ChatPrefix);
                break;
            case "rdebug":
                if (rest == "overlay")
                    ScreenRenderer.ForceOverlay = !ScreenRenderer.ForceOverlay;
                else if (rest == "over")
                    ScreenRenderer.ForceOverEverything = !ScreenRenderer.ForceOverEverything;
                else if (rest == "ladder")
                {
                    ScreenRenderer.DebugLadder = !ScreenRenderer.DebugLadder;
                    Renderer.ResetLadder();
                }
                else if (rest.StartsWith("mode", StringComparison.Ordinal))
                {
                    ScreenRenderer.DebugMode = rest[4..].Trim() switch
                    {
                        "shader" => DepthMode.Shader,
                        "hardware" => DepthMode.Hardware,
                        "none" => DepthMode.None,
                        _ => null,
                    };
                }
                else if (rest.StartsWith("fail", StringComparison.Ordinal))
                {
                    WallRenderer.Pass.LadderFail = rest[4..].Trim();
                    Renderer.ResetLadder();
                }
                else if (rest == "info")
                    WallRenderer.Pass.ShowInfo = !WallRenderer.Pass.ShowInfo;
                else if (rest == "nocopy")
                    WallRenderer.Pass.NoDepthCopy = !WallRenderer.Pass.NoDepthCopy;
                else if (rest == "depth")
                    WallRenderer.Pass.ShowDepth = !WallRenderer.Pass.ShowDepth;
                else if (rest == "rawview")
                    FrameInjector.RawViewMatrix = !FrameInjector.RawViewMatrix;
                else
                    WallRenderer.Pass.IgnoreDepth = !WallRenderer.Pass.IgnoreDepth;
                ChatGui.Print($"Wall screen debug: ignore depth {WallRenderer.Pass.IgnoreDepth} · show scene info {WallRenderer.Pass.ShowInfo} · show depth {WallRenderer.Pass.ShowDepth} · no depth copy {WallRenderer.Pass.NoDepthCopy} · raw view matrix {FrameInjector.RawViewMatrix} · force overlay {ScreenRenderer.ForceOverlay} · over everything {ScreenRenderer.ForceOverEverything} · self-test on any card {ScreenRenderer.DebugLadder} · mode {ScreenRenderer.DebugMode?.ToString() ?? "auto"} · fail {(WallRenderer.Pass.LadderFail.Length > 0 ? WallRenderer.Pass.LadderFail : "none")}", ChatPrefix);
                break;
            case "experimental":
                Configuration.ExperimentalDepth = rest switch { "on" => true, "off" => false, _ => !Configuration.ExperimentalDepth };
                Configuration.Save();
                ChatGui.Print(Configuration.ExperimentalDepth
                    ? "Experimental mode on: the screen's depth settings are in Settings → Screen. /matinee experimental off goes back."
                    : "Experimental mode off.", ChatPrefix);
                break;
            case "nameplates":
                if (rest is "on" or "off")
                {
                    Configuration.HideNamePlatesWhileWatching = rest == "on";
                    Configuration.Save();
                    if (rest == "off")
                        NamePlates.Restore();
                }

                ChatGui.Print($"{NamePlates.Describe()} · option {Configuration.HideNamePlatesWhileWatching}", ChatPrefix);
                break;
            case "rprobe":
                WallRenderer.Pass.ProbeArmed = true;
                ChatGui.Print("Probe armed: keep the TV in view and wait a moment for the result.", ChatPrefix);
                break;
            case "rtrace":
                RenderTrace.Start();
                break;
            case "bench":
                Benchmark.Start(Video.Device);
                break;
            case "stop":
                var also = Twitch.Active ? " and Twitch" : Link.Active ? " and the video link" : WindowShare.Active ? " and the app you shared" : "";
                HighPerformance.Stop(everything: true);
                Notify.Info(also.Length > 0 ? $"Stopped the party{also}" : "Left the party");
                break;
            default:
                ChatGui.Print(Usage, ChatPrefix);
                break;
        }
    }
}
