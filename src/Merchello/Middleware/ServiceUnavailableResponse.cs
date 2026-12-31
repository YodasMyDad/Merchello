using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Merchello.Middleware;

/// <summary>
/// Tells a shopper or a client to try again shortly. Nothing keeps the answer.
/// </summary>
internal static class ServiceUnavailableResponse
{
    public static async Task WriteAsync(HttpContext context, string apiMessage, string pageMessage)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "5";
        context.Response.Headers.CacheControl = "no-store";

        if (IsApiRequest(context))
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new { error = apiMessage }), context.RequestAborted);
        }
        else
        {
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync(pageMessage, context.RequestAborted);
        }
    }

    private static bool IsApiRequest(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        return path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/umbraco/api/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/umbraco/merchello/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/merchello/mcp", StringComparison.OrdinalIgnoreCase) ||
            context.Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase);
    }
}
