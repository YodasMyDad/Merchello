using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticAssets;

namespace Merchello.Middleware;

/// <summary>
/// Tells static files apart from requests that Merchello or the site handles. Routing decides: a request that matched
/// a controller, page or hub is never a static file, whatever its last segment looks like.
/// </summary>
internal static class StaticFileRequest
{
    private static readonly string[] ApiPrefixes =
        ["/api/", "/umbraco/api/", "/umbraco/merchello/", "/umbraco/ai/", "/merchello/"];

    private static readonly string[] StaticPrefixes = ["/App_Plugins/", "/media/"];

    private static readonly string[] StaticExtensions =
    [
        ".js", ".css", ".map", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".woff", ".woff2", ".ico"
    ];

    /// <summary>
    /// For middleware that runs after routing. The path only counts when no route matched.
    /// </summary>
    public static bool IsStaticFile(HttpContext context)
    {
        if (context.GetEndpoint() is { } endpoint)
        {
            // MapStaticAssets serves files through endpoints too
            return endpoint.Metadata.GetMetadata<StaticAssetDescriptor>() != null;
        }

        return IsStaticFilePath(context.Request.Path.Value);
    }

    /// <summary>
    /// For middleware that runs before routing, where only the path is known. An API path is never a static file.
    /// </summary>
    public static bool IsStaticFilePath(string? path) =>
        !string.IsNullOrEmpty(path) &&
        !StartsWithAny(path, ApiPrefixes) &&
        (StartsWithAny(path, StaticPrefixes) || EndsWithAny(path, StaticExtensions));

    private static bool StartsWithAny(string path, string[] prefixes)
    {
        foreach (var prefix in prefixes)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool EndsWithAny(string path, string[] extensions)
    {
        foreach (var extension in extensions)
        {
            if (path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
