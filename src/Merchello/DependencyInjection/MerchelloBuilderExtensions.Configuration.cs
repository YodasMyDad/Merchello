using Merchello.Core.Accounting;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Caching.Models;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.DataSync;
using Merchello.Core.Email;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.ProductFeeds;
using Merchello.Core.Products.Models;
using Merchello.Core.ProductSync;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Webhooks.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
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

        // Wrap Umbraco's pooled IDbContextFactory so first-boot Install -> Run transitions cannot
        // poison DbContextPool<MerchelloDbContext> with an unconfigured provider-less context.
        WrapMerchelloDbContextFactory(builder.Services);

        // Core settings (structural/deployment config + initial bootstrap defaults before DB store save)
        builder.Services.Configure<MerchelloSettings>(builder.Config.GetSection("Merchello"));
        builder.Services.PostConfigure<MerchelloSettings>(options =>
        {
            ReplaceArrayIfConfigured<string>(builder.Config, "Merchello:OptionTypeAliases", v => options.OptionTypeAliases = v);
            ReplaceArrayIfConfigured<string>(builder.Config, "Merchello:OptionUiAliases", v => options.OptionUiAliases = v);
            ReplaceArrayIfConfigured<string>(builder.Config, "Merchello:ProductViewLocations", v => options.ProductViewLocations = v);
        });

        // Google Shopping taxonomy feed mappings and cache settings
        builder.Services.Configure<GoogleShoppingCategorySettings>(builder.Config.GetSection("Merchello:GoogleShoppingCategories"));
        // Checkout infrastructure configuration (session timeouts, unpaid invoice expiration)
        builder.Services.Configure<CheckoutSettings>(builder.Config.GetSection("Merchello:Checkout"));
        // Abandoned checkout settings: bind legacy path FIRST so canonical Merchello:AbandonedCheckout always wins
        builder.Services.Configure<AbandonedCheckoutSettings>(builder.Config.GetSection("Merchello:Checkout:AbandonedCart"));
        builder.Services.Configure<AbandonedCheckoutSettings>(builder.Config.GetSection("Merchello:AbandonedCheckout"));
        // Cache durations for products, customers, etc.
        builder.Services.Configure<CacheOptions>(builder.Config.GetSection("Merchello:Cache"));
        // Currency exchange rate provider and refresh intervals
        builder.Services.Configure<ExchangeRateOptions>(builder.Config.GetSection("Merchello:ExchangeRates"));
        // Product feed refresh cadence (automatic product/promotions snapshot rebuilds)
        builder.Services.Configure<ProductFeedSettings>(builder.Config.GetSection("Merchello:ProductFeeds"));
        // Product import/export sync settings (worker interval, retention, file/image limits)
        builder.Services.Configure<ProductSyncSettings>(builder.Config.GetSection("Merchello:ProductSync"));
        // Unified store migration & data sync settings
        builder.Services.Configure<DataSyncSettings>(builder.Config.GetSection("Merchello:DataSync"));
        // Outbound webhook delivery settings (retries, timeouts)
        builder.Services.Configure<WebhookSettings>(builder.Config.GetSection("Merchello:Webhooks"));
        builder.Services.PostConfigure<WebhookSettings>(options =>
        {
            ReplaceArrayIfConfigured<int>(builder.Config, "Merchello:Webhooks:RetryDelaysSeconds", v => options.RetryDelaysSeconds = v);
        });
        // Email infrastructure configuration (templates, retries, attachments)
        builder.Services.Configure<EmailSettings>(builder.Config.GetSection("Merchello:Email"));
        builder.Services.PostConfigure<EmailSettings>(options =>
        {
            ReplaceArrayIfConfigured<string>(builder.Config, "Merchello:Email:TemplateViewLocations", v => options.TemplateViewLocations = v);
            ReplaceArrayIfConfigured<int>(builder.Config, "Merchello:Email:RetryDelaysSeconds", v => options.RetryDelaysSeconds = v);
        });
        // Invoice payment reminder timing (bootstrap defaults; managed in Backoffice Settings)
        builder.Services.Configure<InvoiceReminderSettings>(builder.Config.GetSection("Merchello:Invoices:Reminders"));
        // Protocol infrastructure settings (UCP, TLS, manifest caching)
        builder.Services.Configure<ProtocolSettings>(builder.Config.GetSection("Merchello:Protocols"));
        builder.Services.PostConfigure<ProtocolSettings>(options =>
            ApplyConfiguredUcpAllowedAgents(builder.Config, options));
        // Fulfilment provider settings (retries, polling intervals)
        builder.Services.Configure<Core.Fulfilment.FulfilmentSettings>(builder.Config.GetSection("Merchello:Fulfilment"));
        builder.Services.PostConfigure<Core.Fulfilment.FulfilmentSettings>(options =>
        {
            ReplaceArrayIfConfigured<int>(builder.Config, "Merchello:Fulfilment:RetryDelaysMinutes", v => options.RetryDelaysMinutes = v);
        });
        // Upsell feature settings (suggestions per location, cache duration, event retention)
        builder.Services.Configure<UpsellSettings>(builder.Config.GetSection("Merchello:Upsells"));
        // Granular RBAC authorization mode & administrator bypass
        builder.Services.Configure<MerchelloAuthorizationOptions>(builder.Config.GetSection("Merchello:Authorization"));
        // Built-in MCP server infrastructure options & kill-switch
        builder.Services.Configure<McpOptions>(builder.Config.GetSection("Merchello:Mcp"));
        // Domain-wide compliance audit trail retention, privacy, and redaction options
        builder.Services.Configure<AuditTrailOptions>(builder.Config.GetSection("Merchello:AuditTrail"));
        builder.Services.PostConfigure<AuditTrailOptions>(options =>
        {
            ReplaceArrayIfConfigured<string>(builder.Config, "Merchello:AuditTrail:SensitiveFields", v => options.SensitiveFields = v);
            ReplaceArrayIfConfigured<AuditAction>(builder.Config, "Merchello:AuditTrail:ExcludedActions", v => options.ExcludedActions = v);
            ReplaceArrayIfConfigured<string>(builder.Config, "Merchello:AuditTrail:ExcludedEntityTypes", v => options.ExcludedEntityTypes = v);
        });

        return builder;
    }

    private static void WrapMerchelloDbContextFactory(IServiceCollection services)
    {
        var existingDescriptor = services.LastOrDefault(
            descriptor => descriptor.ServiceType == typeof(IDbContextFactory<MerchelloDbContext>));
        if (existingDescriptor is null)
        {
            return;
        }

        services.Remove(existingDescriptor);
        services.AddSingleton<IDbContextFactory<MerchelloDbContext>>(serviceProvider =>
        {
            var innerFactory = ResolveInnerDbContextFactory(existingDescriptor, serviceProvider);
            var initialOptions = serviceProvider.GetRequiredService<DbContextOptions<MerchelloDbContext>>();
            return new ResilientMerchelloDbContextFactory(innerFactory, initialOptions, serviceProvider);
        });
    }

    private static IDbContextFactory<MerchelloDbContext> ResolveInnerDbContextFactory(
        ServiceDescriptor descriptor,
        IServiceProvider serviceProvider)
    {
        if (descriptor.ImplementationInstance is IDbContextFactory<MerchelloDbContext> instance)
        {
            return instance;
        }

        if (descriptor.ImplementationFactory is not null)
        {
            return (IDbContextFactory<MerchelloDbContext>)descriptor.ImplementationFactory(serviceProvider);
        }

        if (descriptor.ImplementationType is not null)
        {
            return (IDbContextFactory<MerchelloDbContext>)ActivatorUtilities.CreateInstance(
                serviceProvider,
                descriptor.ImplementationType);
        }

        throw new InvalidOperationException(
            $"Unable to resolve inner {nameof(IDbContextFactory<MerchelloDbContext>)} registration.");
    }

    /// <summary>
    /// Replaces a pre-initialized default array property when explicitly configured in IConfiguration,
    /// preventing .NET's ConfigurationBinder from appending configured entries onto C# defaults.
    /// </summary>
    private static void ReplaceArrayIfConfigured<T>(
        IConfiguration configuration,
        string sectionPath,
        Action<T[]> apply)
    {
        var configured = configuration.GetSection(sectionPath).Get<T[]>();
        if (configured is { Length: > 0 })
        {
            apply(configured);
        }
    }

    internal static void ApplyConfiguredUcpAllowedAgents(IConfiguration configuration, ProtocolSettings options)
    {
        var section = configuration.GetSection("Merchello:Protocols:Ucp:AllowedAgents");
        if (section.Exists())
        {
            // Preserve explicit empty arrays ([]) as deny-all instead of falling back to wildcard ["*"].
            options.Ucp.AllowedAgents = section.Get<List<string>>() ?? [];
        }
    }
}
