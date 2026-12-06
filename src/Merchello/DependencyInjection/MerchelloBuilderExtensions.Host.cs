using System.Threading.RateLimiting;
using Merchello.Authorization;
using Merchello.Composers;
using Merchello.Extensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Api.Common.OpenApi;
using Umbraco.Cms.Api.Management.OpenApi;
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

        builder.AddBackOfficeOpenApiDocument(Core.Constants.ApiName, doc => doc
            .WithTitle("Merchello Backoffice API")
            .WithUiTitle("Merchello Backoffice API")
            .WithBackOfficeAuthentication());

        builder.AddBackOfficeOpenApiDocument(Core.Constants.StorefrontApiName, doc => doc
            .WithTitle("Merchello Storefront API")
            .WithUiTitle("Merchello Storefront API")
            .ConfigureOpenApiOptions(options =>
            {
                options.AddDocumentTransformer((document, _, _) =>
                {
                    document.Info.Description = "Public checkout and storefront endpoints for headless clients.";
                    return Task.CompletedTask;
                });
            }));

        return builder;
    }
}
