using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Helpers;

namespace Merchello.Core.Mcp.Security;

/// <summary>
/// Resolves canonical host-root base URLs for MCP OAuth discovery, webhook instructions, and Backoffice review links.
/// Precedence: <c>Mcp.PublicBaseUrl</c> → <c>Ucp.PublicBaseUrl</c> (origin root) → <c>Protocols.PublicBaseUrl</c> (origin root) →
/// <c>Store.WebsiteUrl</c> (origin root) → request origin + <c>PathBase</c>.
/// Storefront path prefixes (e.g. <c>/eu</c>, <c>/uk</c>) are stripped from fallback storefront URLs so
/// host-root endpoints (<c>/merchello/mcp</c>, <c>/merchello/oauth/*</c>, <c>/.well-known/*</c>, <c>/umbraco/*</c>) never 404.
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
        var normalizedPathBase = string.IsNullOrWhiteSpace(requestPathBase)
            ? string.Empty
            : "/" + requestPathBase.Trim().Trim('/');

        // Explicit MCP override preserves any configured virtual application PathBase (e.g. https://shop.com/app)
        if (StoreUrlHelper.NormalizeStoreBaseUrl(runtimeSettings?.Mcp?.PublicBaseUrl) is { } explicitMcpBase)
        {
            return explicitMcpBase;
        }

        // Fallback storefront/protocol URLs may include a multi-store path prefix (e.g. https://shop.com/eu);
        // strip the storefront prefix to origin root (plus ASP.NET Core PathBase if hosted in a sub-app).
        string?[] originFallbacks =
        [
            runtimeSettings?.Ucp?.PublicBaseUrl,
            runtimeSettings?.Protocols?.PublicBaseUrl,
            runtimeSettings?.Merchello?.Store?.WebsiteUrl
        ];

        foreach (var candidate in originFallbacks)
        {
            if (StoreUrlHelper.NormalizeOriginRoot(candidate) is { } origin)
            {
                return $"{origin}{normalizedPathBase}".TrimEnd('/');
            }
        }

        if (!string.IsNullOrWhiteSpace(requestHost))
        {
            var scheme = string.IsNullOrWhiteSpace(requestScheme) ? Uri.UriSchemeHttps : requestScheme.Trim();
            return $"{scheme}://{requestHost.Trim()}{normalizedPathBase}".TrimEnd('/');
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
}
