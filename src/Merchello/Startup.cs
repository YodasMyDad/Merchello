using System.Reflection;
using Merchello.Core.Accounting.Providers.Interfaces;
using Merchello.Core.Actions.Interfaces;
using Merchello.Core.AddressLookup.Providers.Interfaces;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Adapters.Interfaces;
using Merchello.Core.Discounts.Providers.Interfaces;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.HealthChecks.Interfaces;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.DependencyInjection;

namespace Merchello;

/// <summary>
/// Extension methods for adding Merchello services to the Umbraco builder.
/// </summary>
public static class Startup
{
    private sealed class MerchelloRegistrationMarker;

    /// <summary>
    /// Adds Merchello to the Umbraco builder using an explicit host opt-in.
    /// Safe to invoke multiple times — duplicate calls are ignored.
    /// </summary>
    /// <param name="builder">The Umbraco builder to add services to.</param>
    /// <param name="pluginAssemblies">Optional assemblies containing Merchello plugin extensions (providers, resolvers, etc.).</param>
    /// <returns>The builder for method chaining.</returns>
    public static IUmbracoBuilder AddMerchello(this IUmbracoBuilder builder, IEnumerable<Assembly>? pluginAssemblies = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (builder.Services.Any(s => s.ServiceType == typeof(MerchelloRegistrationMarker)))
        {
            return builder;
        }

        builder.Services.AddSingleton<MerchelloRegistrationMarker>();

        builder
            .AddMerchelloConfiguration()
            .AddMerchelloHostIntegration()
            .AddMerchelloHttpClients()
            .AddMerchelloServices()
            .AddMerchelloBackgroundJobs()
            .AddMerchelloNotificationsAndRouting();

        RegisterPluginAssemblies(pluginAssemblies);

        return builder;
    }

    private static void RegisterPluginAssemblies(IEnumerable<Assembly>? pluginAssemblies)
    {
        List<Assembly> assembliesToScan = (pluginAssemblies ?? [])
            .Distinct()
            .ToList();

        assembliesToScan.Add(typeof(Startup).Assembly);
        assembliesToScan.Add(typeof(MerchelloDbContext).Assembly);
        assembliesToScan.AddRange(AssemblyManager.GetRegisteredPluginAssemblies());
        assembliesToScan.AddRange(DiscoverProviderAssemblies());

        AssemblyManager.SetAssemblies(assembliesToScan.Distinct().ToArray());
    }

    /// <summary>
    /// Discovers assemblies containing provider, strategy, resolver, and protocol adapter implementations.
    /// Scans all loaded assemblies for types implementing provider interfaces.
    /// </summary>
    private static IEnumerable<Assembly> DiscoverProviderAssemblies()
    {
        var paymentProviderType = typeof(IPaymentProvider);
        var shippingProviderType = typeof(IShippingProvider);
        var fulfilmentProviderType = typeof(IFulfilmentProvider);
        var orderGroupingStrategyType = typeof(IOrderGroupingStrategy);
        var exchangeRateProviderType = typeof(IExchangeRateProvider);
        var taxProviderType = typeof(ITaxProvider);
        var addressLookupProviderType = typeof(IAddressLookupProvider);
        var emailAttachmentType = typeof(IEmailAttachment);
        var commerceProtocolAdapterType = typeof(ICommerceProtocolAdapter);
        var productFeedResolverType = typeof(IProductFeedValueResolver);
        var healthCheckType = typeof(IHealthCheck);
        var merchelloActionType = typeof(IMerchelloAction);
        var importSourceAdapterType = typeof(IImportSourceAdapter);
        var discountRuleProviderType = typeof(IDiscountRuleProvider);
        var priceAdjusterType = typeof(IPriceAdjuster);
        var amountAdjusterType = typeof(IAmountAdjuster);
        var searchProviderType = typeof(Merchello.Core.Search.Providers.Interfaces.ISearchProvider);
        var reviewProviderType = typeof(IReviewProvider);

        HashSet<Assembly> discoveredAssemblies = [];

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var assemblyName = assembly.GetName().Name;
            if (assemblyName == null ||
                assemblyName.StartsWith("System", StringComparison.OrdinalIgnoreCase) ||
                assemblyName.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                assemblyName.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase) ||
                assemblyName.StartsWith("mscorlib", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var types = assembly.GetExportedTypes();
                var hasProviders = types.Any(t =>
                    t.IsClass && !t.IsAbstract &&
                    (paymentProviderType.IsAssignableFrom(t) ||
                     shippingProviderType.IsAssignableFrom(t) ||
                     fulfilmentProviderType.IsAssignableFrom(t) ||
                     orderGroupingStrategyType.IsAssignableFrom(t) ||
                     exchangeRateProviderType.IsAssignableFrom(t) ||
                     taxProviderType.IsAssignableFrom(t) ||
                     addressLookupProviderType.IsAssignableFrom(t) ||
                     emailAttachmentType.IsAssignableFrom(t) ||
                     commerceProtocolAdapterType.IsAssignableFrom(t) ||
                     productFeedResolverType.IsAssignableFrom(t) ||
                     healthCheckType.IsAssignableFrom(t) ||
                     merchelloActionType.IsAssignableFrom(t) ||
                     importSourceAdapterType.IsAssignableFrom(t) ||
                     discountRuleProviderType.IsAssignableFrom(t) ||
                     priceAdjusterType.IsAssignableFrom(t) ||
                     amountAdjusterType.IsAssignableFrom(t) ||
                     searchProviderType.IsAssignableFrom(t) ||
                     reviewProviderType.IsAssignableFrom(t)));

                if (hasProviders)
                {
                    discoveredAssemblies.Add(assembly);
                }
            }
            catch (Exception ex) when (ex is ReflectionTypeLoadException or TypeLoadException or NotSupportedException or FileNotFoundException)
            {
                // Expected for dynamic assemblies, collectible assemblies, or assemblies with missing dependencies.
            }
        }

        return discoveredAssemblies;
    }
}
