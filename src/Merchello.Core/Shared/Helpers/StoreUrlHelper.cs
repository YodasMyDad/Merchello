namespace Merchello.Core.Shared.Helpers;

/// <summary>
/// Canonical multi-store URL helper separating host-root endpoints
/// (<c>/umbraco/...</c>, <c>/api/...</c>, <c>/merchello/...</c>, <c>/.well-known/...</c>, <c>/media/...</c>)
/// from storefront-relative routes that must preserve a store's path prefix
/// (e.g. <c>https://shop.example.com/eu</c> + <c>/checkout/recover/tok</c> → <c>https://shop.example.com/eu/checkout/recover/tok</c>).
/// </summary>
public static class StoreUrlHelper
{
    /// <summary>
    /// Extracts the normalized path prefix (e.g. <c>"/eu"</c> or <c>""</c>) from an absolute store URL.
    /// </summary>
    public static string ExtractPathPrefix(string? websiteUrl)
    {
        if (!TryParseHttpUri(websiteUrl, out var uri))
        {
            return string.Empty;
        }

        var trimmed = uri.AbsolutePath.Trim('/');
        return string.IsNullOrEmpty(trimmed) ? string.Empty : "/" + trimmed;
    }

    /// <summary>
    /// Normalizes a configured URL to its origin root (<c>scheme://authority</c>), stripping any store path prefix.
    /// Returns <c>null</c> if <paramref name="candidate"/> is not a valid HTTP/HTTPS absolute URI.
    /// </summary>
    public static string? NormalizeOriginRoot(string? candidate, bool forceHttps = false)
    {
        if (!TryParseHttpUri(candidate, out var uri))
        {
            return null;
        }

        uri = ApplyForceHttps(uri, forceHttps);
        return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    /// <summary>
    /// Normalizes a configured store base URL preserving any store path prefix (e.g. <c>https://shop.example.com/eu</c>).
    /// Returns <c>null</c> if <paramref name="candidate"/> is not a valid HTTP/HTTPS absolute URI.
    /// </summary>
    public static string? NormalizeStoreBaseUrl(string? candidate, bool forceHttps = false)
    {
        if (!TryParseHttpUri(candidate, out var uri))
        {
            return null;
        }

        uri = ApplyForceHttps(uri, forceHttps);
        var origin = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        var path = uri.AbsolutePath.TrimEnd('/');
        return string.IsNullOrEmpty(path) ? origin : $"{origin}{path}";
    }

    /// <summary>
    /// Builds a host-root absolute URL (stripping any store path prefix such as <c>/eu</c> from <paramref name="websiteUrl"/>)
    /// for routes mounted at the ASP.NET Core host root (<c>/umbraco/...</c>, <c>/api/...</c>, <c>/merchello/...</c>,
    /// <c>/.well-known/...</c>, <c>/media/...</c>).
    /// Falls back to the normalized root-relative path if <paramref name="websiteUrl"/> is empty or invalid.
    /// </summary>
    public static string BuildOriginRootUrl(string? websiteUrl, string rootPath, bool forceHttps = false)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return NormalizeOriginRoot(websiteUrl, forceHttps) ?? string.Empty;
        }

        var trimmedPath = rootPath.Trim();
        if (TryParseHttpUri(trimmedPath, out var absoluteUri))
        {
            return ApplyForceHttps(absoluteUri, forceHttps).AbsoluteUri;
        }

        var normalizedPath = trimmedPath.StartsWith('/') ? trimmedPath : $"/{trimmedPath}";
        var origin = NormalizeOriginRoot(websiteUrl, forceHttps);
        return string.IsNullOrEmpty(origin) ? normalizedPath : $"{origin}{normalizedPath}";
    }

    /// <summary>
    /// Builds a host-root absolute URL, returning <c>null</c> when <paramref name="websiteUrl"/> is missing or invalid.
    /// </summary>
    public static string? TryBuildOriginRootUrl(string? websiteUrl, string? rootPath, bool forceHttps = false)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return null;
        }

        var trimmedPath = rootPath.Trim();
        if (TryParseHttpUri(trimmedPath, out var absoluteUri))
        {
            return ApplyForceHttps(absoluteUri, forceHttps).AbsoluteUri;
        }

        var origin = NormalizeOriginRoot(websiteUrl, forceHttps);
        if (string.IsNullOrEmpty(origin))
        {
            return null;
        }

        var normalizedPath = trimmedPath.StartsWith('/') ? trimmedPath : $"/{trimmedPath}";
        return $"{origin}{normalizedPath}";
    }

    /// <summary>
    /// Builds a storefront absolute URL that preserves any path prefix configured on <paramref name="websiteUrl"/>
    /// (e.g. <c>https://shop.example.com/eu</c> + <c>/checkout/recover/tok</c> →
    /// <c>https://shop.example.com/eu/checkout/recover/tok</c>) without double-prefixing.
    /// Falls back to the normalized relative path if <paramref name="websiteUrl"/> is empty or invalid.
    /// </summary>
    public static string BuildStorefrontUrl(string? websiteUrl, string relativePath, bool forceHttps = false)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return NormalizeStoreBaseUrl(websiteUrl, forceHttps) ?? string.Empty;
        }

        var trimmedPath = relativePath.Trim();
        if (TryParseHttpUri(trimmedPath, out var absoluteUri))
        {
            return ApplyForceHttps(absoluteUri, forceHttps).AbsoluteUri;
        }

        var normalizedPath = trimmedPath.StartsWith('/') ? trimmedPath : $"/{trimmedPath}";
        if (!TryParseHttpUri(websiteUrl, out var baseUri))
        {
            return normalizedPath;
        }

        baseUri = ApplyForceHttps(baseUri, forceHttps);
        var origin = baseUri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        var prefix = baseUri.AbsolutePath.TrimEnd('/');

        if (!string.IsNullOrEmpty(prefix) && HasPrefixOnSegmentBoundary(normalizedPath, prefix))
        {
            return $"{origin}{normalizedPath}";
        }

        return $"{origin}{prefix}{normalizedPath}";
    }

    /// <summary>
    /// Builds a storefront absolute URL, returning <c>null</c> when <paramref name="websiteUrl"/> is missing or invalid.
    /// </summary>
    public static string? TryBuildStorefrontUrl(string? websiteUrl, string? relativePath, bool forceHttps = false)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        var trimmedPath = relativePath.Trim();
        if (TryParseHttpUri(trimmedPath, out var absoluteUri))
        {
            return ApplyForceHttps(absoluteUri, forceHttps).AbsoluteUri;
        }

        if (!TryParseHttpUri(websiteUrl, out _))
        {
            return null;
        }

        return BuildStorefrontUrl(websiteUrl, trimmedPath, forceHttps);
    }

    private static bool TryParseHttpUri(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (!parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !parsed.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    private static Uri ApplyForceHttps(Uri uri, bool forceHttps)
    {
        if (!forceHttps || !uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return uri;
        }

        var builder = new UriBuilder(uri)
        {
            Scheme = Uri.UriSchemeHttps,
            Port = uri.Port == 80 ? -1 : uri.Port
        };
        return builder.Uri;
    }

    private static bool HasPrefixOnSegmentBoundary(string normalizedPath, string prefix)
    {
        if (normalizedPath.Equals(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            normalizedPath.Length > prefix.Length)
        {
            var next = normalizedPath[prefix.Length];
            return next is '/' or '?' or '#';
        }

        return false;
    }
}
