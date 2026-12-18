using System.Net;
using Merchello.Core.DataSync.Adapters;
using Merchello.Core.DataSync.Services;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ProductSync.Services;
using Merchello.Core.Reviews.Providers.BuiltIn;
using Merchello.Core.Shared.Security;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.DependencyInjection;

namespace Merchello.DependencyInjection;

internal static partial class MerchelloBuilderExtensions
{
    internal static IUmbracoBuilder AddMerchelloHttpClients(this IUmbracoBuilder builder)
    {
        builder.Services.AddHttpClient(nameof(ProductSyncService), client =>
        {
            // Product image import enforces its own cancellation tokens.
            // Keep client timeout uncapped and disable auto-redirect to revalidate each hop.
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Merchello-ProductSync/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => UrlSecurityValidator.CreateSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli));

        builder.Services.AddHttpClient(DataSyncMediaService.HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Merchello-DataSync/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => UrlSecurityValidator.CreateSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli));

        builder.Services.AddHttpClient(ShopifyAdminApiSourceAdapter.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(45);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Merchello-DataSync-Shopify/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => UrlSecurityValidator.CreateSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli));

        builder.Services.AddHttpClient("Webhooks", client =>
        {
            // Per-subscription webhook timeout is enforced via cancellation tokens in WebhookDispatcher.
            // Keep HttpClient timeout uncapped to avoid a hidden global 100s ceiling.
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(() => UrlSecurityValidator.CreateSafeSocketsHttpHandler());

        builder.Services.AddHttpClient("UcpWebhooks", client =>
        {
            // Per-request UCP webhook timeout is enforced in UcpOrderWebhookHandler via CancellationToken.
            // Keep the factory default uncapped so per-request timeouts are the effective ceiling.
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(() => UrlSecurityValidator.CreateSafeSocketsHttpHandler());

        builder.Services.AddHttpClient("UcpAgentProfile", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        }).ConfigurePrimaryHttpMessageHandler(() => UrlSecurityValidator.CreateSafeSocketsHttpHandler());

        builder.Services.AddHttpClient("UcpFlowStrict", client =>
        {
            // Strict UCP flow tester executes real signed HTTP calls to configured public base URL.
            // Enforce SSRF protection and disable auto-redirect just like UcpWebhooks/UcpAgentProfile.
            client.Timeout = TimeSpan.FromSeconds(45);
        }).ConfigurePrimaryHttpMessageHandler(() => UrlSecurityValidator.CreateSafeSocketsHttpHandler());

        builder.Services.AddHttpClient("GoogleAutoDiscount", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        });

        builder.Services.AddHttpClient("FedEx", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        });

        builder.Services.AddHttpClient("UPS", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        });

        builder.Services.AddHttpClient("DHL", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        });

        builder.Services.AddHttpClient("EasyPost", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        });

        builder.Services.AddHttpClient("Shipmondo", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        });

        builder.Services.AddHttpClient("Avalara", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        });

        builder.Services.AddHttpClient("StripeTax", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        });

        builder.Services.AddHttpClient("TaxJar", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        });

        builder.Services.AddHttpClient("ShipBob", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => UrlSecurityValidator.CreateSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli));

        builder.Services.AddHttpClient("Stripe", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        });

        builder.Services.AddHttpClient("PayPal", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        });

        builder.Services.AddHttpClient("AmazonPay", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => UrlSecurityValidator.CreateSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli));

        builder.Services.AddHttpClient("WorldPay", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        });

        builder.Services.AddHttpClient("Mollie", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        });

        builder.Services.AddHttpClient("Quickpay", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        });

        builder.Services.AddHttpClient("Revolut", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        });

        builder.Services.AddHttpClient("ShopPay", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => UrlSecurityValidator.CreateSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli));

        builder.Services.AddHttpClient("Buckaroo", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        });

        builder.Services.AddHttpClient("NetsEasy", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        });

        builder.Services.AddHttpClient("Opayo", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        });

        builder.Services.AddHttpClient("Kustom", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        });

        builder.Services.AddHttpClient("Klarna", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        });

        builder.Services.AddHttpClient("AddressLookup", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        });

        builder.Services.AddHttpClient(FrankfurterExchangeRateProvider.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => UrlSecurityValidator.CreateMetadataSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli));

        builder.Services.AddHttpClient(ReviewsIoReviewProvider.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Merchello-Reviews/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => UrlSecurityValidator.CreateSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli));

        builder.Services.AddHttpClient(TrustpilotReviewProvider.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Merchello-Reviews/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => UrlSecurityValidator.CreateSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli));

        builder.Services.AddHttpClient(FeefoReviewProvider.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Merchello-Reviews/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => UrlSecurityValidator.CreateSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli));

        return builder;
    }
}
