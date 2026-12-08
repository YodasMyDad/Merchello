using Merchello.Core.Settings.Models;

namespace Merchello.Core.Mcp.Security;

/// <summary>
/// Resolves canonical public base URLs for MCP OAuth discovery, webhook instructions, and Backoffice review links.
/// Precedence: <c>Mcp.PublicBaseUrl</c> → <c>Ucp.PublicBaseUrl</c> → <c>Protocols.PublicBaseUrl</c> →
/// <c>Store.WebsiteUrl</c> → request origin.
/// </summary>
public static class McpUrlHelper
{
    public const string McpEndpointPath = "/merchello/mcp";
    public const string OAuthIssuerPath = "/merchello/oauth";
    public const string ProtectedResourceMetadataPath = "/.well-known/oauth-protected-resource/merchello/mcp";
    public const string AuthorizationServerMetadataPath = "/.well-known/oauth-authorization-server/merchello/oauth";

    public static string ResolveBaseUrl(
        MerchelloStoreRuntimeSettings? runtimeSettings,
        string? requestScheme = null,
        string? requestHost = null,
        string? requestPathBase = null)
    {
        string?[] candidates =
        [
            runtimeSettings?.Mcp?.PublicBaseUrl,
            runtimeSettings?.Ucp?.PublicBaseUrl,
            runtimeSettings?.Protocols?.PublicBaseUrl,
            runtimeSettings?.Merchello?.Store?.WebsiteUrl
        ];

        foreach (var candidate in candidates)
        {
            if (TryNormalizeOrigin(candidate, out var normalized))
            {
                return normalized;
            }
        }

        if (!string.IsNullOrWhiteSpace(requestHost))
        {
            var scheme = string.IsNullOrWhiteSpace(requestScheme) ? Uri.UriSchemeHttps : requestScheme.Trim();
            var pathBase = string.IsNullOrWhiteSpace(requestPathBase) ? string.Empty : requestPathBase.Trim().TrimEnd('/');
            return $"{scheme}://{requestHost.Trim()}{pathBase}".TrimEnd('/');
        }

        return "https://localhost";
    }

    public static string AppendQueryParameters(string baseUrl, IEnumerable<KeyValuePair<string, string?>> parameters)
    {
        var separator = baseUrl.Contains('?') ? '&' : '?';
        var parts = new List<string>();
        foreach (var (key, value) in parameters)
        {
            if (value == null)
            {
                continue;
            }

            parts.Add($"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}");
        }

        if (parts.Count == 0)
        {
            return baseUrl;
        }

        return $"{baseUrl}{separator}{string.Join('&', parts)}";
    }

    private static bool TryNormalizeOrigin(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        normalized = $"{uri.GetLeftPart(UriPartial.Authority)}{path}".TrimEnd('/');
        return true;
    }
}
