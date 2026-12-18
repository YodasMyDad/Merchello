using System.Text;
using Merchello.Core.Localization.Factories;

namespace Merchello.Core.Seo.Helpers;

/// <summary>
/// Canonical path validation, normalization, reserved-prefix protection, and RFC 3986
/// escaping helpers for product URL history, redirects, and XML sitemaps.
/// </summary>
public static class UrlRedirectPathHelper
{
    public const int MaxPathLength = 800;

    private static readonly string[] ReservedSourcePrefixes =
    [
        "/umbraco",
        "/api",
        "/app_plugins",
        "/merchello",
        "/checkout",
        "/discount",
        "/.well-known",
        "/sitemap-products"
    ];

    /// <summary>
    /// Normalizes a culture string (trimmed canonical casing) and its lowercase DB uniqueness key.
    /// </summary>
    public static (string? Culture, string CultureKey) NormalizeCulture(string? culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            return (null, string.Empty);
        }

        var normalized = LocalizationTranslationFactory.NormalizeCulture(culture);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return (null, string.Empty);
        }

        if (normalized.Length > 20)
        {
            normalized = normalized[..20];
        }

        return (normalized, normalized.ToLowerInvariant());
    }

    /// <summary>
    /// Converts a product slug (e.g. "blue-jacket" or "/products/blue-jacket/") into a canonical
    /// lowercase path starting with '/' (or null if blank/invalid).
    /// </summary>
    public static string? NormalizeSlugPath(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        return TryNormalizePath(slug, allowRootSlash: false, isSourcePath: false, out var normalized, out _)
            ? normalized
            : null;
    }

    /// <summary>
    /// Validates and normalizes a redirect source path (must be a safe local path, not root '/',
    /// no external scheme, no query/fragment, no traversal, and not a reserved system/backoffice prefix).
    /// </summary>
    public static bool TryNormalizeSourcePath(string? rawPath, out string normalized, out string? errorMessage) =>
        TryNormalizePath(rawPath, allowRootSlash: false, isSourcePath: true, out normalized, out errorMessage);

    /// <summary>
    /// Validates and normalizes a redirect target path (must be a safe local path beginning with '/',
    /// never an external URL or protocol-relative URL; '/' is allowed for redirecting to the homepage).
    /// </summary>
    public static bool TryNormalizeTargetPath(string? rawPath, out string normalized, out string? errorMessage) =>
        TryNormalizePath(rawPath, allowRootSlash: true, isSourcePath: false, out normalized, out errorMessage);

    /// <summary>
    /// Validates that a redirect HTTP status code is supported (301 Permanent or 302 Temporary).
    /// </summary>
    public static bool IsValidStatusCode(int statusCode) => statusCode is 301 or 302;

    /// <summary>
    /// Escapes each path segment according to RFC 3986 while preserving '/' separators so non-ASCII
    /// localized slugs (e.g. "/da/blå-jakke") produce valid HTTP Location headers and XML sitemap URLs.
    /// </summary>
    public static string EscapePathPreservingSlashes(string normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath) || normalizedPath == "/")
        {
            return "/";
        }

        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var builder = new StringBuilder(normalizedPath.Length + 16);
        foreach (var segment in segments)
        {
            builder.Append('/');
            builder.Append(Uri.EscapeDataString(segment));
        }

        return builder.ToString();
    }

    /// <summary>
    /// Normalizes a decoded incoming HTTP request path (without store prefix) for O(1) dictionary lookup.
    /// </summary>
    public static string? NormalizeLookupPath(string? rawDecodedPath)
    {
        if (string.IsNullOrWhiteSpace(rawDecodedPath))
        {
            return null;
        }

        var trimmed = rawDecodedPath.Trim();
        var queryOrFragment = trimmed.IndexOfAny(['?', '#']);
        if (queryOrFragment >= 0)
        {
            trimmed = trimmed[..queryOrFragment];
        }

        trimmed = trimmed.Trim('/');
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return null;
        }

        return "/" + string.Join('/', segments).ToLowerInvariant();
    }

    private static bool TryNormalizePath(
        string? rawPath,
        bool allowRootSlash,
        bool isSourcePath,
        out string normalized,
        out string? errorMessage)
    {
        normalized = string.Empty;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            errorMessage = isSourcePath ? "Source path is required." : "Target path is required.";
            return false;
        }

        var value = rawPath.Trim();

        // Reject control characters (prevents header injection / malformed URLs)
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                errorMessage = "Path must not contain control characters.";
                return false;
            }
        }

        // Reject external URLs, protocol-relative URLs, backslashes, and dangerous schemes
        if (value.Contains("://", StringComparison.Ordinal) ||
            value.StartsWith("//", StringComparison.Ordinal) ||
            value.StartsWith("/\\", StringComparison.Ordinal) ||
            value.Contains('\\') ||
            value.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            value.Contains(':'))
        {
            errorMessage = "Path must be a local relative path (external URLs and schemes are not allowed).";
            return false;
        }

        if (value.IndexOfAny(['?', '#']) >= 0)
        {
            errorMessage = "Path must not contain query strings or URL fragments.";
            return false;
        }

        // Decode percent-encoded characters safely so "/%C3%A5" and "/å" normalize identically
        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            errorMessage = "Path contains invalid percent-encoding.";
            return false;
        }

        foreach (var ch in decoded)
        {
            if (char.IsControl(ch) || ch is '\\' or '?' or '#' or ':')
            {
                errorMessage = "Path contains invalid characters.";
                return false;
            }
        }

        var rawSegments = decoded.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
        {
            if (allowRootSlash)
            {
                normalized = "/";
                return true;
            }

            errorMessage = "Source path cannot be the site root '/'.";
            return false;
        }

        var cleanSegments = new List<string>(rawSegments.Length);
        foreach (var seg in rawSegments)
        {
            var trimmedSeg = seg.Trim();
            if (string.IsNullOrEmpty(trimmedSeg))
            {
                continue;
            }

            if (trimmedSeg is "." or ".." || trimmedSeg.Contains("..", StringComparison.Ordinal))
            {
                errorMessage = "Path must not contain directory traversal segments.";
                return false;
            }

            cleanSegments.Add(trimmedSeg.ToLowerInvariant());
        }

        if (cleanSegments.Count == 0)
        {
            if (allowRootSlash)
            {
                normalized = "/";
                return true;
            }

            errorMessage = "Source path cannot be empty.";
            return false;
        }

        var candidate = "/" + string.Join('/', cleanSegments);
        if (candidate.Length > MaxPathLength)
        {
            errorMessage = $"Path cannot exceed {MaxPathLength} characters.";
            return false;
        }

        if (isSourcePath && IsReservedSourcePath(candidate))
        {
            errorMessage = $"Source path '{candidate}' targets a reserved system route and cannot be redirected.";
            return false;
        }

        normalized = candidate;
        return true;
    }

    private static bool IsReservedSourcePath(string normalizedLowerPath)
    {
        foreach (var prefix in ReservedSourcePrefixes)
        {
            if (normalizedLowerPath.Equals(prefix, StringComparison.Ordinal) ||
                normalizedLowerPath.StartsWith(prefix + "/", StringComparison.Ordinal) ||
                (prefix == "/sitemap-products" && normalizedLowerPath.StartsWith("/sitemap-products", StringComparison.Ordinal) &&
                 normalizedLowerPath.EndsWith(".xml", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }
}
