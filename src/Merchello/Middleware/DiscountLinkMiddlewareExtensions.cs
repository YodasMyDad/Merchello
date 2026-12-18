using Microsoft.AspNetCore.Builder;

namespace Merchello.Middleware;

public static class DiscountLinkMiddlewareExtensions
{
    public static IApplicationBuilder UseDiscountLinks(this IApplicationBuilder app) =>
        app.UseMiddleware<DiscountLinkMiddleware>();
}
