using ViewInFFXIV.Shared;

namespace ViewInFFXIV.Host;

/// <summary>
/// What the stream browser shows (a Twitch channel, or the video on any web page): the page knowledge the helper
/// needs to keep only the video on the TV, read how it is doing, and give it the TV's sound.
/// </summary>
internal interface IStreamSource
{
    /// <summary><see cref="StreamKinds"/>.</summary>
    string Kind { get; }

    /// <summary>
    /// For <see cref="ManagedBrowser"/>: with true, the page shows only the video (or our own black card); with false,
    /// the page is back as it is. Returns true while the page is made clean.
    /// </summary>
    string TheaterScript(bool on);

    /// <summary>True once the opened page (not the one before it) is loaded and made clean.</summary>
    string ReadyScript { get; }

    /// <summary>Called every second while the stream browser runs.</summary>
    Task RefreshAsync(ManagedBrowser browser);

    /// <summary>Remembers the spatial audio values (gain already includes your volume); the next refresh applies them.</summary>
    void SetAudio(double gain, double pan);

    /// <summary>Fills in this source's part of the status.</summary>
    void Fill(StreamStatus status, bool watching, bool shown);

    void Reset();
}
