using System.Text.RegularExpressions;

namespace ViewInFFXIV.Shared;

/// <summary>A link to a web page with a video on it, from any site.</summary>
public static partial class VideoLink
{
    /// <summary>
    /// The page in the text: "https://site.com/…", "www.site.com/…", or a link inside other words. Null when there is
    /// none.
    /// </summary>
    public static Uri? Parse(string? text)
    {
        text = text?.Trim() ?? "";
        var match = SchemeRegex().Match(text);
        if (match.Success)
            text = match.Value;
        else if (BareRegex().Match(text) is { Success: true } bare)
            text = "https://" + bare.Value;
        else
            return null;

        return Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && uri.Host.Contains('.')
            ? uri
            : null;
    }

    /// <summary>The site's name, as people say it: "vimeo.com".</summary>
    public static string Site(Uri uri) =>
        uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;

    /// <summary>A YouTube page (a playlist, a channel…): those stay with the party, as before.</summary>
    public static bool IsYouTube(Uri uri) =>
        uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase)
        || uri.Host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
        || uri.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex SchemeRegex();

    // "site.com/video/123" typed without https://: a single word with a dot in the host.
    [GeneratedRegex(@"^(?:www\.)?[a-z0-9-]+(?:\.[a-z0-9-]+)+(?::\d+)?(?:[/?#]\S*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex BareRegex();
}
