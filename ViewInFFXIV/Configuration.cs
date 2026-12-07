using System.Numerics;
using Dalamud.Configuration;
using ViewInFFXIV.Media;

namespace ViewInFFXIV;

[Serializable]
public sealed class PlacementPreset
{
    public string Name { get; set; } = "";

    public bool Enabled { get; set; }

    public float ScreenX { get; set; }

    public float ScreenY { get; set; }

    public float ScreenZ { get; set; }

    public float ScreenYaw { get; set; }

    public float ScreenPitch { get; set; }

    public float ScreenWidth { get; set; } = 3.2f;

    public float PlaceDistance { get; set; } = 4.5f;

    public float PlaceHeight { get; set; } = 1.35f;

    public float PlaceStrafe { get; set; }

    public bool HasAnchor { get; set; }

    public float AnchorX { get; set; }

    public float AnchorY { get; set; }

    public float AnchorZ { get; set; }

    public float AnchorYaw { get; set; }

    /// <summary>The house this spot belongs to (see <see cref="World.HouseLocator"/>); 0 = any house of the zone.</summary>
    public ulong HouseId { get; set; }

    /// <summary>When the spot was last shown (UTC ticks), to bring back the one you used last in a house.</summary>
    public long LastUsed { get; set; }
}

[Serializable]
public sealed class TerritoryPresets
{
    public uint TerritoryId { get; set; }

    public string ActivePresetName { get; set; } = "";

    public List<PlacementPreset> Presets { get; set; } = [];
}

/// <summary>Where the TV is: on a wall in the world, or a picture on your own UI.</summary>
public enum ScreenMode
{
    InGame,
    OnUi,
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 5;

    public List<TerritoryPresets> SavedPlacements { get; set; } = [];

    public bool ScreenEnabled { get; set; }

    /// <summary>In game (a wall, to watch with people in the room) or on your UI (goes wherever you go).</summary>
    public ScreenMode ScreenMode { get; set; } = ScreenMode.InGame;

    /// <summary>On UI: the screen is shown. Separate from <see cref="ScreenEnabled"/>, which follows the zone's spot.</summary>
    public bool UiScreenShown { get; set; } = true;

    /// <summary>On UI: the screen cannot be moved or resized.</summary>
    public bool UiScreenLocked { get; set; }

    public bool KeepScreenWhenUiHidden { get; set; }

    /// <summary>Draw the screen in the game's own UI layer so chat bubbles, name plates and the HUD stay on top.</summary>
    public bool DrawBehindGameUi { get; set; } = true;

    /// <summary>Walls and furniture up to this many metres in front of the screen are covered by it; people never are.</summary>
    public float ScreenCoverDepth { get; set; } = 1f;

    /// <summary>With the UI on top: name plates and housing item markers still do not show over the screen.</summary>
    public bool HideWorldUiOnScreen { get; set; } = true;

    /// <summary>
    /// Show the screen over everything in the scene instead of hiding it behind objects and people. Null (never
    /// touched): off. Only offered on cards where the depth test works, or in experimental mode.
    /// </summary>
    public bool? ScreenOverEverything { get; set; }

    /// <summary>
    /// /matinee experimental: on AMD and Intel cards the screen always shows over everything (the depth test hid it
    /// entirely on an AMD Radeon RX 9070 XT), and its depth settings are hidden. This turns them back on.
    /// </summary>
    public bool ExperimentalDepth { get; set; }

    /// <summary>
    /// Version 5.5.0.3's checkbox. It was saved as false for everyone who opened the settings, so only true counts
    /// (a choice); false means the choice was never made. Superseded by <see cref="ScreenOverEverything"/>.
    /// </summary>
    public bool IgnoreSceneDepth { get; set; }

    /// <summary>
    /// While a video is on the wall TV in your zone, hide every name plate and item marker, without touching the game's
    /// name plate settings (<see cref="World.NamePlateHider"/>).
    /// </summary>
    public bool HideNamePlatesWhileWatching { get; set; }

    /// <summary>The mini remote (<see cref="Windows.RemoteWindow"/>) is shown during a party.</summary>
    public bool RemoteShown { get; set; }

    public uint ScreenTerritory { get; set; }

    public float ScreenX { get; set; }

    public float ScreenY { get; set; }

    public float ScreenZ { get; set; }

    public float ScreenYaw { get; set; }

    public float ScreenPitch { get; set; }

    public float ScreenWidth { get; set; } = 3.2f;

    public float PlaceDistance { get; set; } = 4.5f;

    public float PlaceHeight { get; set; } = 1.35f;

    public float PlaceStrafe { get; set; }

    public bool HasAnchor { get; set; }

    public float AnchorX { get; set; }

    public float AnchorY { get; set; }

    public float AnchorZ { get; set; }

    public float AnchorYaw { get; set; }

    /// <summary>English subtitles wanted (applied to every video instead of YouTube's default).</summary>
    public bool SubtitlesOn { get; set; }

    /// <summary>YouTube volume, 0-100 (yours only, not synced to the room).</summary>
    public int Volume { get; set; } = 100;

    public string LastRoomUrl { get; set; } = "";

    /// <summary>Your "Up next" list; the first one starts when the room's video ends.</summary>
    public List<VideoInfo> UpNext { get; set; } = [];

    /// <summary>Recently watched, newest first.</summary>
    public List<VideoInfo> History { get; set; } = [];

    /// <summary>Videos you starred, newest first.</summary>
    public List<VideoInfo> Favourites { get; set; } = [];

    public bool AutoAdvance { get; set; } = true;

    /// <summary>Twitch channels you watched, newest first.</summary>
    public List<string> TwitchRecent { get; set; } = [];

    /// <summary>Twitch and video link volume, 0-100 (yours only).</summary>
    public int TwitchVolume { get; set; } = 100;

    /// <summary>
    /// Video links can be watched together with the party, through Matinee's sync relay. What goes through it is
    /// encrypted with a key from the party's invite, which the relay never sees.
    /// </summary>
    public bool WatchTogether { get; set; } = true;

    /// <summary>A link a friend shares opens on your TV by itself, while you're watching the party.</summary>
    public bool OpenSharedLinks { get; set; } = true;

    /// <summary>
    /// The sync relay friends meet on to watch links together (relay/ in the repository), the same for everyone in the
    /// party. Empty: watching together is off.
    /// </summary>
    public string SyncRelay { get; set; } = "";

    /// <summary>"auto" (Brave, else Chrome, else Edge) or a browser id from <see cref="Shared.Browsers"/>.</summary>
    public string Browser { get; set; } = Shared.Browsers.Auto;

    /// <summary>Sound comes from the TV: fades with distance, pans with the camera, silent outside its zone.</summary>
    public bool SpatialAudio { get; set; } = true;

    /// <summary>Yalms past the screen over which the sound fades out.</summary>
    public float HearingRange { get; set; } = 20f;

    public Vector3 ScreenPosition => new(ScreenX, ScreenY, ScreenZ);

    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
