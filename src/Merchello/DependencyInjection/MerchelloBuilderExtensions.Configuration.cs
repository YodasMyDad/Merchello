using Merchello.Core.Accounting;
using Merchello.Core.Caching.Models;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ProductFeeds;
using Merchello.Core.Products.Models;
using Merchello.Core.ProductSync;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Webhooks.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Persistence.EFCore;
using Umbraco.Extensions;

namespace Merchello.DependencyInjection;

internal static partial class MerchelloBuilderExtensions
{
    internal static IUmbracoBuilder AddMerchelloConfiguration(this IUmbracoBuilder builder)
    {
        // Register MerchelloDbContext with Umbraco's database provider (automatically uses same DB as Umbraco)
        builder.Services.AddUmbracoDbContext<MerchelloDbContext>((serviceProvider, options, connectionString, providerName) =>
        {
            options.UseUmbracoDatabaseProvider(serviceProvider);
            options.ConfigureWarnings(w =>
            {
                w.Ignore(SqlServerEventId.SavepointsDisabledBecauseOfMARS);
                w.Ignore(RelationalEventId.MultipleCollectionIncludeWarning);
            });
        }, shareUmbracoConnection: true);

        // Core settings (currency, tax, store defaults)
        builder.Services.Configure<MerchelloSettings>(builder.Config.GetSection("Merchello"));
        // Google Shopping taxonomy feed mappings and cache settings
        builder.Services.Configure<GoogleShoppingCategorySettings>(builder.Config.GetSection("Merchello:GoogleShoppingCategories"));
        // Checkout flow configuration (guest checkout, session timeouts)
        builder.Services.Configure<CheckoutSettings>(builder.Config.GetSection("Merchello:Checkout"));
        // Abandoned cart detection and recovery email timing (supports legacy and nested sections)
        builder.Services.Configure<AbandonedCheckoutSettings>(builder.Config.GetSection("Merchello:AbandonedCheckout"));
        builder.Services.Configure<AbandonedCheckoutSettings>(builder.Config.GetSection("Merchello:Checkout:AbandonedCart"));
        // Cache durations for products, customers, etc.
        builder.Services.Configure<CacheOptions>(builder.Config.GetSection("Merchello:Cache"));
        // Currency exchange rate provider and refresh intervals
        builder.Services.Configure<ExchangeRateOptions>(builder.Config.GetSection("Merchello:ExchangeRates"));
        // Product feed refresh cadence (automatic product/promotions snapshot rebuilds)
        builder.Services.Configure<ProductFeedSettings>(builder.Config.GetSection("Merchello:ProductFeeds"));
        // Product import/export sync settings (worker interval, retention, file/image limits)
        builder.Services.Configure<ProductSyncSettings>(builder.Config.GetSection("Merchello:ProductSync"));
        // Outbound webhook delivery settings (retries, timeouts)
        builder.Services.Configure<WebhookSettings>(builder.Config.GetSection("Merchello:Webhooks"));
        // Email provider configuration (SMTP, templates)
        builder.Services.Configure<EmailSettings>(builder.Config.GetSection("Merchello:Email"));
        // Invoice payment reminder and overdue notification timing
        builder.Services.Configure<InvoiceReminderSettings>(builder.Config.GetSection("Merchello:Invoices:Reminders"));
        // Protocol infrastructure settings (UCP, etc.)
        builder.Services.Configure<ProtocolSettings>(builder.Config.GetSection("Merchello:Protocols"));
        // Fulfilment provider settings (retries, polling intervals)
        builder.Services.Configure<Core.Fulfilment.FulfilmentSettings>(builder.Config.GetSection("Merchello:Fulfilment"));
        // Upsell feature settings (suggestions per location, cache duration, event retention)
        builder.Services.Configure<UpsellSettings>(builder.Config.GetSection("Merchello:Upsells"));

        return builder;
    }
}
