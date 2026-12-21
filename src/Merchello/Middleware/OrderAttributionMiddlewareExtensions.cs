using Microsoft.AspNetCore.Builder;

namespace Merchello.Middleware;

public static class OrderAttributionMiddlewareExtensions
{
    public static IApplicationBuilder UseOrderAttribution(this IApplicationBuilder app) =>
        app.UseMiddleware<OrderAttributionMiddleware>();
}
