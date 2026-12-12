using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.WebUtilities;

namespace Merchello.Site.Shared.Extensions;

public static partial class HtmlHelperExtensions
{
    private static readonly HashSet<string> AllowedYouTubeHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "youtube.com",
        "www.youtube.com",
        "m.youtube.com",
        "youtu.be",
        "youtube-nocookie.com",
        "www.youtube-nocookie.com"
    };

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex YouTubeVideoIdRegex();

    /// <summary>
    /// Creates an HTML iframe embed snippet for a valid YouTube video URL, or an empty string if invalid.
    /// </summary>
    public static string EmbedYouTubeVideo(this IHtmlHelper helper, string? url)
    {
        var videoId = TryExtractYouTubeVideoId(url);
        if (videoId is null)
        {
            return string.Empty;
        }

        var encodedId = HtmlEncoder.Default.Encode(videoId);
        return $"<iframe src=\"https://www.youtube.com/embed/{encodedId}?rel=0\" loading=\"lazy\" class=\"w-full aspect-video\" frameborder=\"0\" allow=\"accelerometer; autoplay; gyroscope\" referrerpolicy=\"strict-origin-when-cross-origin\" allowfullscreen></iframe>";
    }

    internal static string? TryExtractYouTubeVideoId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();
        if (trimmed.ContainsAny("<>\r\n\"'"))
        {
            return null;
        }

        var candidate = trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"https://{trimmed}";

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!AllowedYouTubeHosts.Contains(uri.Host))
        {
            return null;
        }

        string? videoId = null;
        if (string.Equals(uri.Host, "youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 1)
            {
                videoId = segments[0];
            }
        }
        else
        {
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 1 && string.Equals(segments[0], "watch", StringComparison.OrdinalIgnoreCase))
            {
                var query = QueryHelpers.ParseQuery(uri.Query);
                if (query.TryGetValue("v", out var values))
                {
                    videoId = values.FirstOrDefault();
                }
            }
            else if (segments.Length == 2 &&
                     (string.Equals(segments[0], "embed", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(segments[0], "shorts", StringComparison.OrdinalIgnoreCase)))
            {
                videoId = segments[1];
            }
        }

        if (string.IsNullOrEmpty(videoId) || !YouTubeVideoIdRegex().IsMatch(videoId))
        {
            return null;
        }

        return videoId;
    }

    private static bool ContainsAny(this string value, string chars)
    {
        foreach (var ch in chars)
        {
            if (value.Contains(ch))
            {
                return true;
            }
        }

        return false;
    }
}
