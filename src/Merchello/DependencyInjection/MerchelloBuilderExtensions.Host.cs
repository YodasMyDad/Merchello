using System.Threading.RateLimiting;
using Merchello.Authorization;
using Merchello.Authorization.Mapping;
using Merchello.Composers;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Models;
using Merchello.Extensions;
using Merchello.Middleware;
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
using Umbraco.Cms.Api.Management.Mapping.Permissions;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Infrastructure.Manifest;
using Umbraco.Cms.Infrastructure.Persistence.Mappers;
using Umbraco.Cms.Web.Common.ApplicationBuilder;

namespace Merchello.DependencyInjection;

internal static partial class MerchelloBuilderExtensions
{
    internal static IUmbracoBuilder AddMerchelloHostIntegration(this IUmbracoBuilder builder)
    {
        // Dedicated section & granular RBAC authorization policies for Merchello backoffice APIs and SignalR hubs
        builder.Services.AddSingleton<IAuthorizationHandler, MerchelloSectionAuthorizationHandler>();
        builder.Services.AddSingleton<IAuthorizationHandler, MerchelloPermissionAuthorizationHandler>();
        builder.Services.AddAuthorization(MerchelloAuthorizationPolicies.Register);

        // Native Umbraco User Group granular permission mappers (Refund Caps)
        builder.Services.AddSingleton<IPermissionMapper, MerchelloRefundCapPermissionMapper>();
        builder.Services.AddSingleton<IPermissionPresentationMapper, MerchelloRefundCapPermissionMapper>();

        // Dynamic Backoffice manifest so Umbraco's cacheBuster tracks the installed Merchello version across upgrades
        builder.Services.AddSingleton<IPackageManifestReader, MerchelloPackageManifestReader>();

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
                // Partition by remote IP rather than the spoofable UCP-Agent header so clients
                // cannot bypass rate limits or allocate unbounded limiter partitions by rotating headers.
                var partitionKey = $"ucp-ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

                return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 120,
                    Window = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 10
                });
            });

            options.AddPolicy("mcp-oauth", httpContext =>
            {
                var partitionKey = $"mcp-oauth-ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

                return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 60,
                    Window = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 5
                });
            });

            options.AddPolicy("mcp", httpContext =>
            {
                var partitionKey = $"mcp-ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

                return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 300,
                    Window = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 10
                });
            });
        });

        // GoogleAutoDiscountMiddleware and AgentAuthenticationMiddleware are registered
        // in UmbracoPipelineFilter.PostPipeline below, strictly after MerchelloStoreContextMiddleware
        // so both observe the resolved per-store IStoreContext.

        // Align ASP.NET Core Session IdleTimeout with CheckoutSettings.SessionSlidingTimeoutMinutes
        // (so ASP.NET Core's 20m default never silently truncates Merchello's 30m checkout timeout)
        // and apply Merchello:Cookies settings when configured for cross-site SPA setups.
        var cookieSettings = new StorefrontCookieSettings();
        builder.Config.GetSection("Merchello:Cookies").Bind(cookieSettings);
        var checkoutSettings = new CheckoutSettings();
        builder.Config.GetSection("Merchello:Checkout").Bind(checkoutSettings);
        builder.Services.PostConfigure<SessionOptions>(options =>
        {
            if (checkoutSettings.SessionSlidingTimeoutMinutes > 0)
            {
                var desiredIdleTimeout = TimeSpan.FromMinutes(checkoutSettings.SessionSlidingTimeoutMinutes);
                if (options.IdleTimeout < desiredIdleTimeout)
                {
                    options.IdleTimeout = desiredIdleTimeout;
                }
            }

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

        // Register Merchello rate limiter (post-routing so [EnableRateLimiting] metadata is visible),
        // store context middleware followed by Google Auto Discount and Agent Authentication middleware
        // (post-pipeline so OpenIddict authentication & authorization have already run, Backoffice
        // per-store RBAC sees the authenticated Umbraco user, and store-scoped middlewares observe
        // the resolved IStoreContext), and SignalR hubs via Umbraco's pipeline filter.
        builder.Services.Configure<UmbracoPipelineOptions>(options =>
            options.AddFilter(new UmbracoPipelineFilter(
                "Merchello",
                postRouting: app => app.UseRateLimiter(),
                postPipeline: app =>
                {
                    app.UseMiddleware<MerchelloStoreContextMiddleware>();
                    app.UseGoogleAutoDiscount();
                    app.UseAgentAuthentication();
                },
                endpoints: app => app.UseEndpoints(endpoints => endpoints.MapMerchelloHubs()))));

        builder.Services.Configure<RazorViewEngineOptions>(options =>
        {
            options.ViewLocationFormats.Add("/Views/{1}/{0}.cshtml");
            options.ViewLocationFormats.Add("/Views/Shared/{0}.cshtml");
            options.ViewLocationFormats.Add("/Views/Shared/Merchello/Widgets/{0}.cshtml");
            options.ViewLocationFormats.Add("/Views/{0}.cshtml");
            options.ViewLocationFormats.Add("/App_Plugins/Merchello/Views/{0}.cshtml");
            options.ViewLocationFormats.Add("/App_Plugins/Merchello/Views/Widgets/{0}.cshtml");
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
