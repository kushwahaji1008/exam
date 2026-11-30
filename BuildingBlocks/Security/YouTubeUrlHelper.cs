using System.Text.RegularExpressions;

namespace ExamPlatform.BuildingBlocks.Security;

/// <summary>
/// Validates and normalizes video URLs to enforce the platform's YouTube-only video delivery policy.
/// Self-hosted video uploads and non-YouTube video URLs are rejected.
/// </summary>
public static partial class YouTubeUrlHelper
{
    private static readonly HashSet<string> AllowedYouTubeHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "youtube.com",
        "www.youtube.com",
        "m.youtube.com",
        "music.youtube.com",
        "youtube-nocookie.com",
        "www.youtube-nocookie.com"
    };

    private static readonly HashSet<string> ShortYouTubeHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "youtu.be",
        "www.youtu.be"
    };

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$", RegexOptions.Compiled)]
    private static partial Regex VideoIdRegex();

    public static bool TryExtractVideoId(string? rawUrl, out string videoId)
    {
        videoId = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUrl))
            return false;

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string candidate = string.Empty;
        if (ShortYouTubeHosts.Contains(uri.Host))
        {
            candidate = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        }
        else if (AllowedYouTubeHosts.Contains(uri.Host))
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0 || string.Equals(segments[0], "watch", StringComparison.OrdinalIgnoreCase))
            {
                candidate = ParseQueryParam(uri.Query, "v") ?? string.Empty;
            }
            else if (segments.Length >= 2 &&
                     (string.Equals(segments[0], "embed", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(segments[0], "shorts", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(segments[0], "live", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(segments[0], "v", StringComparison.OrdinalIgnoreCase)))
            {
                candidate = segments[1];
            }
        }
        else
        {
            return false;
        }

        if (!VideoIdRegex().IsMatch(candidate))
            return false;

        videoId = candidate;
        return true;
    }

    public static bool TryNormalizeWatchUrl(string? rawUrl, out string canonicalWatchUrl)
    {
        if (TryExtractVideoId(rawUrl, out var videoId))
        {
            canonicalWatchUrl = $"https://www.youtube.com/watch?v={videoId}";
            return true;
        }

        canonicalWatchUrl = string.Empty;
        return false;
    }

    public static bool TryBuildEmbedUrl(string? rawUrl, out string embedUrl)
    {
        if (TryExtractVideoId(rawUrl, out var videoId))
        {
            embedUrl = $"https://www.youtube-nocookie.com/embed/{videoId}?rel=0&modestbranding=1";
            return true;
        }

        embedUrl = string.Empty;
        return false;
    }

    public static string RequireValidWatchUrl(string? rawUrl, string fieldName = "VideoUrl")
    {
        if (!TryNormalizeWatchUrl(rawUrl, out var canonical))
        {
            throw new ArgumentException(
                $"{fieldName} must be a valid YouTube URL (e.g., https://www.youtube.com/watch?v=... or https://youtu.be/...). Direct video file uploads are disabled.");
        }

        return canonical;
    }

    private static string? ParseQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query))
            return null;

        var trimmed = query.TrimStart('?');
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx <= 0) continue;
            var paramKey = Uri.UnescapeDataString(pair[..idx]);
            if (string.Equals(paramKey, key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(pair[(idx + 1)..]);
            }
        }

        return null;
    }
}
