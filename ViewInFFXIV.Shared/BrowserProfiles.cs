namespace ViewInFFXIV.Shared;

/// <summary>
/// The browser profiles Matinee keeps: one per use (party, its video, Twitch, video link) and browser, all apart from your own.
/// </summary>
public static class BrowserProfiles
{
    // Folder name prefixes; the party's profiles have none.
    public const string Party = "";
    /// <summary>The browser that plays the party's video on the TV.</summary>
    public const string Player = "Player-";
    public const string Twitch = "Twitch-";
    public const string Link = "Link-";

    // Cached downloads and compiled scripts only. Sign-ins, site settings and Brave's ad-block lists live elsewhere.
    private static readonly string[] CacheFolders = [Path.Combine("Default", "Cache"), Path.Combine("Default", "Code Cache")];

    /// <param name="root">The plugin's configuration folder.</param>
    public static string Folder(string root, string use, BrowserInfo browser) =>
        Path.Combine(root, "Browser", use + char.ToUpperInvariant(browser.Id[0]) + browser.Id[1..]);

    /// <summary>The profiles that exist for a use, whichever browser they belong to.</summary>
    public static IEnumerable<string> Existing(string root, string use) =>
        Browsers.All.Select(b => Folder(root, use, b)).Where(Directory.Exists);

    /// <summary>Empties the cache of a profile no browser is running on.</summary>
    public static void ClearCache(string profileDir)
    {
        // Chromium holds this file for as long as it runs on the profile, and lets others delete its cache meanwhile.
        if (File.Exists(Path.Combine(profileDir, "lockfile")))
            throw new IOException("The browser is still open. Close it and try again.");

        foreach (var folder in CacheFolders.Select(f => Path.Combine(profileDir, f)).Where(Directory.Exists))
            Directory.Delete(folder, recursive: true);
    }
}
