using System.Threading.RateLimiting;
using Merchello.Authorization;
using Merchello.Composers;
using Merchello.Core.Shared.Models;
using Merchello.Extensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
using Umbraco.Cms.Api.Common.OpenApi;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Web.Common.ApplicationBuilder;

namespace Merchello.DependencyInjection;

internal static partial class MerchelloBuilderExtensions
{
    internal static IUmbracoBuilder AddMerchelloHostIntegration(this IUmbracoBuilder builder)
    {
        // Dedicated section authorization policy for Merchello backoffice APIs and SignalR hubs
        builder.Services.AddSingleton<IAuthorizationHandler, MerchelloSectionAuthorizationHandler>();
        builder.Services.AddAuthorization(MerchelloAuthorizationPolicies.Register);

        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("downloads", httpContext =>
            {
                var partitionKey = httpContext.User.Identity?.IsAuthenticated == true &&
                                   !string.IsNullOrWhiteSpace(httpContext.User.Identity.Name)
                    ? $"user:{httpContext.User.Identity.Name}"
                    : $"ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

                return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 30,
                    Window = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 5
                });
            });

            options.AddPolicy("ucp", httpContext =>
            {
                var agentHeader = httpContext.Request.Headers["UCP-Agent"].FirstOrDefault();
                var partitionKey = !string.IsNullOrWhiteSpace(agentHeader)
                    ? $"ucp-agent:{agentHeader}"
                    : $"ucp-ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

                return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 120,
                    Window = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 10
                });
            });
        });

        // Keep Merchello middleware registration internal once the host has opted in.
        builder.Services.AddTransient<IStartupFilter, MerchelloStartupFilter>();

        // Align ASP.NET Core Session cookie with Merchello:Cookies when cross-site SPA cookie settings are configured.
        // Without this, CheckoutSession state in HttpContext.Session is dropped on cross-site fetch() requests.
        var cookieSettings = new StorefrontCookieSettings();
        builder.Config.GetSection("Merchello:Cookies").Bind(cookieSettings);
        if (cookieSettings.SameSite.HasValue || !string.IsNullOrWhiteSpace(cookieSettings.Domain))
        {
            builder.Services.PostConfigure<SessionOptions>(options =>
            {
                if (cookieSettings.SameSite.HasValue)
                {
                    options.Cookie.SameSite = cookieSettings.SameSite.Value;
                    if (cookieSettings.SameSite.Value == SameSiteMode.None)
                    {
                        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                    }
                }

                if (!string.IsNullOrWhiteSpace(cookieSettings.Domain))
                {
                    options.Cookie.Domain = cookieSettings.Domain.Trim();
                }

                if (!string.IsNullOrWhiteSpace(cookieSettings.Path))
                {
                    options.Cookie.Path = cookieSettings.Path.Trim();
                }
            });
        }

        // Register Merchello rate limiter (post-routing so [EnableRateLimiting] metadata is visible)
        // and SignalR hubs via Umbraco's pipeline filter (no Program.cs changes required).
        builder.Services.Configure<UmbracoPipelineOptions>(options =>
            options.AddFilter(new UmbracoPipelineFilter(
                "Merchello",
                postRouting: app => app.UseRateLimiter(),
                endpoints: app => app.UseEndpoints(endpoints => endpoints.MapMerchelloHubs()))));

        builder.Services.Configure<RazorViewEngineOptions>(options =>
        {
            options.ViewLocationFormats.Add("/Views/{1}/{0}.cshtml");
            options.ViewLocationFormats.Add("/Views/Shared/{0}.cshtml");
            options.ViewLocationFormats.Add("/Views/{0}.cshtml");
            options.ViewLocationFormats.Add("/App_Plugins/Merchello/Views/{0}.cshtml");
            options.ViewLocationFormats.Add("/Views/Emails/{0}.cshtml");
            options.ViewLocationFormats.Add("/Views/Emails/Shared/{0}.cshtml");
            options.ViewLocationFormats.Add("/App_Plugins/Merchello/Views/Emails/{0}.cshtml");
            options.ViewLocationFormats.Add("/App_Plugins/Merchello/Views/Emails/Shared/{0}.cshtml");
        });

        builder.Services.AddSingleton<IOperationIdHandler, CustomOperationHandler>();
        builder.Services.Configure<SwaggerGenOptions>(opt =>
        {
            if (!opt.SwaggerGeneratorOptions.SwaggerDocs.ContainsKey(Core.Constants.ApiName))
            {
                opt.SwaggerDoc(Core.Constants.ApiName, new OpenApiInfo
                {
                    Title = "Merchello Backoffice API",
                    Version = "1.0",
                });
            }

            if (!opt.SwaggerGeneratorOptions.SwaggerDocs.ContainsKey(Core.Constants.StorefrontApiName))
            {
                opt.SwaggerDoc(Core.Constants.StorefrontApiName, new OpenApiInfo
                {
                    Title = "Merchello Storefront API",
                    Version = "1.0",
                    Description = "Public checkout and storefront endpoints for headless clients."
                });
            }

            opt.OperationFilter<MerchelloOperationSecurityFilter>();
        });

        return builder;
    }
}
