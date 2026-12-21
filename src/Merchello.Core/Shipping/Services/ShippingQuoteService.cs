using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Caching;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Shipping.Services;

public class ShippingQuoteService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IShippingProviderManager providerRegistry,
    IShippingCostResolver shippingCostResolver,
    IWarehouseProviderConfigService warehouseProviderConfigService,
    ICacheService cacheService,
    IOptions<MerchelloSettings> settings,
    ICurrencyService currencyService,
    ILogger<ShippingQuoteService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ITaxService? taxService = null) : IShippingQuoteService
{
    internal const int MaxExpandedPackagesPerLineItem = 200;
    internal const int MaxPackagesPerShipment = 500;

    private static readonly TimeSpan _quoteCacheTtl = TimeSpan.FromMinutes(10);
    private readonly MerchelloSettings _settings = settings.Value;
    private readonly ICurrencyService _currencyService = currencyService;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    private async Task<string> GetStoreCurrencyCodeAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return _settings.StoreCurrencyCode;
        }

        var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
        return runtime.Merchello.StoreCurrencyCode;
    }

    public async Task<IReadOnlyCollection<ShippingRateQuote>> GetQuotesAsync(
        Basket basket,
        string countryCode,
        string? regionCode = null,
        CancellationToken cancellationToken = default)
    {
        var missingProductReferences = basket.LineItems
            .Where(item => item.LineItemType == LineItemType.Product && !item.ProductId.HasValue)
            .ToList();

        foreach (var missing in missingProductReferences)
        {
            basket.Errors.Add(new BasketError
            {
                Message = "Unable to find related product (Missing line item product id), so unable to calculate shipping.",
                RelatedLineItemId = missing.Id,
                IsShippingError = true
            });
        }

        var shippableLineItems = basket.LineItems
            .Where(item => item.LineItemType == LineItemType.Product && item.ProductId.HasValue && !IsDigitalLineItem(item))
            .ToList();

        if (shippableLineItems.Count == 0)
        {
            return [];
        }

        // Build cache key from in-memory basket contents, pricing/tax flags, and destination BEFORE running
        // expensive provider instantiation and multi-include EF Core product queries.
        var effectiveCurrency = await GetStoreCurrencyCodeAsync(cancellationToken);
        var cacheKey = BuildCacheKey(basket, shippableLineItems, countryCode, regionCode, effectiveCurrency);
        var storeId = storeContext != null && !storeContext.IsAllStoresScope ? storeContext.CurrentStoreId : Guid.Empty;
        var cacheTags = storeId != Guid.Empty
            ? new[] { Constants.CacheTags.ShippingQuotes, StoreCacheKeyHelper.BuildStoreTag(storeId) }
            : new[] { Constants.CacheTags.ShippingQuotes };

        List<BasketError>? unresolvedProductErrors = null;

        var quotes = await cacheService.GetOrCreateAsync<List<ShippingRateQuote>>(
            cacheKey,
            async ct =>
            {
                var (request, requestErrors, enabledProviders) = await BuildRequestAsync(
                    basket,
                    shippableLineItems,
                    countryCode,
                    regionCode,
                    effectiveCurrency,
                    ct);

                if (requestErrors.Count > 0)
                {
                    unresolvedProductErrors = requestErrors;
                }

                if (request.Items.Count == 0)
                {
                    return [];
                }

                return await FetchQuotesFromProvidersAsync(request, enabledProviders, ct);
            },
            _quoteCacheTtl,
            cacheTags,
            cancellationToken);

        if (unresolvedProductErrors is { Count: > 0 })
        {
            foreach (var error in unresolvedProductErrors)
            {
                basket.Errors.Add(error);
            }

            // Do not retain a quote result built while one or more products failed to resolve
            await cacheService.RemoveAsync(cacheKey, cancellationToken);
        }
        else if (quotes.Any(q => q.Errors.Count > 0 && q.ServiceLevels.Count == 0))
        {
            // Do not cache transient carrier errors that returned no usable rates (M9)
            await cacheService.RemoveAsync(cacheKey, cancellationToken);
        }

        return quotes;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<ShippingRateQuote>> GetQuotesForWarehouseAsync(
        GetWarehouseQuotesParameters parameters,
        CancellationToken cancellationToken = default)
    {
        if (parameters.Packages.Count == 0)
        {
            return [];
        }

        // Build cache key specific to this warehouse and destination (store-partitioned so store carrier overrides never collide)
        var destinationCity = parameters.DestinationCity ?? parameters.DestinationAddress?.TownCity;
        var cacheKey = BuildWarehouseCacheKey(
            parameters.WarehouseId,
            parameters.DestinationCountry,
            parameters.DestinationState,
            parameters.DestinationPostal,
            destinationCity,
            parameters.Currency,
            parameters.ItemsSubtotal,
            parameters.Packages);
        var storeId = storeContext != null && !storeContext.IsAllStoresScope ? storeContext.CurrentStoreId : Guid.Empty;
        var cacheTags = storeId != Guid.Empty
            ? new[] { Constants.CacheTags.ShippingQuotes, StoreCacheKeyHelper.BuildStoreTag(storeId) }
            : new[] { Constants.CacheTags.ShippingQuotes };

        var quotes = await cacheService.GetOrCreateAsync<List<ShippingRateQuote>>(
            cacheKey,
            async ct => await FetchQuotesForWarehouseAsync(
                parameters.WarehouseId,
                parameters.WarehouseAddress,
                parameters.Packages,
                parameters.DestinationCountry,
                parameters.DestinationState,
                parameters.DestinationPostal,
                destinationCity,
                parameters.DestinationAddress,
                parameters.Currency,
                parameters.ItemsSubtotal,
                ct),
            _quoteCacheTtl,
            cacheTags,
            cancellationToken);

        if (quotes.Any(q => q.Errors.Count > 0 && q.ServiceLevels.Count == 0))
        {
            // Do not cache transient carrier errors that returned no usable rates (M9)
            await cacheService.RemoveAsync(cacheKey, cancellationToken);
        }

        return quotes;
    }

    private async Task<List<ShippingRateQuote>> FetchQuotesForWarehouseAsync(
        Guid warehouseId,
        Address warehouseAddress,
        IReadOnlyCollection<ShipmentPackage> packages,
        string destinationCountry,
        string? destinationState,
        string? destinationPostal,
        string? destinationCity,
        Address? destinationAddress,
        string currency,
        decimal itemsSubtotal,
        CancellationToken cancellationToken)
    {
        var providers = await providerRegistry.GetEnabledProvidersAsync(cancellationToken);
        List<ShippingRateQuote> quotes = [];

        // Build a minimal request for the providers
        var request = new ShippingQuoteRequest
        {
            OriginWarehouseId = warehouseId,
            OriginAddress = warehouseAddress,
            CountryCode = destinationCountry,
            RegionCode = destinationState,
            PostalCode = destinationPostal,
            City = destinationCity,
            DestinationAddress = destinationAddress,
            CurrencyCode = currency,
            Packages = packages.ToList(),
            Items = [], // No product-specific items - we're fetching warehouse-level rates
            ItemsSubtotal = itemsSubtotal
        };

        // Pre-load warehouse provider configs for dynamic providers
        var warehouseConfigs = await warehouseProviderConfigService.GetByWarehouseAsync(warehouseId, cancellationToken);
        var configLookup = warehouseConfigs.ToDictionary(c => c.ProviderKey, StringComparer.OrdinalIgnoreCase);

        foreach (var provider in providers)
        {
            if (!provider.Provider.IsAvailableFor(request))
            {
                continue;
            }

            try
            {
                var providerKey = provider.Metadata.Key;
                var capabilities = provider.Metadata.ConfigCapabilities;

                if (capabilities?.UsesLiveRates == true)
                {
                    // Dynamic provider: use WarehouseProviderConfig for exclusions and markup
                    if (!configLookup.TryGetValue(providerKey, out var warehouseConfig))
                    {
                        // No warehouse config = use provider with default settings (no markup, no exclusions)
                        warehouseConfig = new WarehouseProviderConfig
                        {
                            WarehouseId = warehouseId,
                            ProviderKey = providerKey,
                            IsEnabled = true,
                            DefaultMarkupPercent = 0
                        };
                    }

                    if (!warehouseConfig.IsEnabled)
                    {
                        continue;
                    }

                    var quote = await provider.Provider.GetRatesForAllServicesAsync(
                        request, warehouseConfig, cancellationToken);

                    if (quote != null)
                    {
                        quotes.Add(new ShippingRateQuote
                        {
                            ProviderKey = quote.ProviderKey,
                            ProviderName = quote.ProviderName,
                            ServiceLevels = quote.ServiceLevels,
                            Metadata = provider.Metadata,
                            IsFallbackRate = quote.IsFallbackRate,
                            FallbackReason = quote.FallbackReason,
                            Errors = quote.Errors
                        });
                    }
                }
                // Non-dynamic and flat-rate providers are handled via the basket-level
                // GetQuotesAsync flow with configured ShippingOption records
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Shipping provider {ProviderKey} failed while retrieving quotes for warehouse {WarehouseId}",
                    provider.Metadata.Key, warehouseId);
            }
        }

        return quotes;
    }

    private string BuildWarehouseCacheKey(
        Guid warehouseId,
        string destinationCountry,
        string? destinationState,
        string? destinationPostal,
        string? destinationCity,
        string currency,
        decimal itemsSubtotal,
        IReadOnlyCollection<ShipmentPackage> packages)
    {
        var destination = string.IsNullOrEmpty(destinationState)
            ? destinationCountry
            : $"{destinationCountry}-{destinationState}";

        if (!string.IsNullOrEmpty(destinationPostal))
        {
            destination = $"{destination}-{destinationPostal}";
        }

        var normalizedCity = destinationCity?.Trim().ToUpperInvariant();
        if (!string.IsNullOrEmpty(normalizedCity))
        {
            destination = $"{destination}-{normalizedCity}";
        }

        // Hash the packages to create a deterministic key
        var packagesString = string.Join("|", packages
            .OrderBy(p => p.WeightKg)
            .ThenBy(p => p.LengthCm)
            .ThenBy(p => p.WidthCm)
            .ThenBy(p => p.HeightCm)
            .Select(p => $"{p.WeightKg}:{p.LengthCm}x{p.WidthCm}x{p.HeightCm}"));

        var packagesHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(packagesString)))[..16];

        var normalizedSubtotal = Math.Round(itemsSubtotal, 2, MidpointRounding.AwayFromZero)
            .ToString("F2", CultureInfo.InvariantCulture);
        var storeId = storeContext != null && !storeContext.IsAllStoresScope ? storeContext.CurrentStoreId : Guid.Empty;
        var suffix = $"wh:{warehouseId}:{destination}:{currency}:{normalizedSubtotal}:{packagesHash}";
        return storeId != Guid.Empty
            ? StoreCacheKeyHelper.BuildKey(storeId, "shipping-quote", suffix)
            : $"{Constants.CacheKeys.ShippingQuotePrefix}{suffix}";
    }

    private string BuildCacheKey(
        Basket basket,
        IReadOnlyList<LineItem> shippableLineItems,
        string countryCode,
        string? regionCode,
        string? currencyCode)
    {
        // Create a deterministic key based on basket contents, pricing/discounts, tax flags, and destination
        var productItems = string.Join("-", shippableLineItems
            .OrderBy(li => li.ProductId)
            .ThenBy(li => li.Sku, StringComparer.Ordinal)
            .ThenBy(li => li.Id)
            .Select(li =>
                $"{li.ProductId}:{li.Sku}:{li.Quantity}:{li.Amount.ToString(CultureInfo.InvariantCulture)}:{li.IsTaxable}:{li.TaxRate.ToString(CultureInfo.InvariantCulture)}"));

        // Include add-on line items in cache key (they affect weight and price-tier totals)
        var addonItems = string.Join("-", basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Addon)
            .OrderBy(li => li.Sku, StringComparer.Ordinal)
            .ThenBy(li => li.GetParentLineItemId())
            .ThenBy(li => li.DependantLineItemSku, StringComparer.Ordinal)
            .ThenBy(li => li.Id)
            .Select(li =>
                $"{li.Sku}:{li.GetParentLineItemId()}:{li.DependantLineItemSku}:{li.Quantity}:{li.Amount.ToString(CultureInfo.InvariantCulture)}:{GetDecimalFromExtendedData(li.ExtendedData, Constants.ExtendedDataKeys.WeightKg).ToString(CultureInfo.InvariantCulture)}"));

        var normalizedCountry = countryCode?.Trim().ToUpperInvariant() ?? string.Empty;
        var normalizedRegion = regionCode?.Trim().ToUpperInvariant();
        var destination = string.IsNullOrEmpty(normalizedRegion)
            ? normalizedCountry
            : $"{normalizedCountry}-{normalizedRegion}";

        var postalCode = basket.ShippingAddress?.PostalCode?.Trim().ToUpperInvariant();
        if (!string.IsNullOrEmpty(postalCode))
        {
            destination = $"{destination}-{postalCode}";
        }

        var city = basket.ShippingAddress?.TownCity?.Trim().ToUpperInvariant();
        if (!string.IsNullOrEmpty(city))
        {
            destination = $"{destination}-{city}";
        }

        var currency = string.IsNullOrWhiteSpace(currencyCode) ? _settings.StoreCurrencyCode : currencyCode;
        var isTaxExemptBasket = ShippingGroupMetricsHelper.IsTaxExemptBasket(basket);

        // Include subtotal/discount/tax/currency flags in content hash so order-value shipping tiers never serve stale cached quotes
        var totalsPart = $"{basket.SubTotal.ToString(CultureInfo.InvariantCulture)}|{basket.Discount.ToString(CultureInfo.InvariantCulture)}|{basket.PricesIncludeTax}|{isTaxExemptBasket}|{basket.Currency}";
        var contentHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{productItems}|{addonItems}|{totalsPart}")))[..16];

        var storeId = storeContext != null && !storeContext.IsAllStoresScope ? storeContext.CurrentStoreId : Guid.Empty;
        var suffix = $"{basket.Id}:{destination}:{currency}:{contentHash}";
        return storeId != Guid.Empty
            ? StoreCacheKeyHelper.BuildKey(storeId, "shipping-quote", suffix)
            : $"{Constants.CacheKeys.ShippingQuotePrefix}{suffix}";
    }

    private async Task<List<ShippingRateQuote>> FetchQuotesFromProvidersAsync(
        ShippingQuoteRequest request,
        IReadOnlyCollection<RegisteredShippingProvider> providers,
        CancellationToken cancellationToken)
    {
        List<ShippingRateQuote> quotes = [];

        // Collect all unique shipping options from all items in the request
        var allOptions = request.Items
            .Where(i => i.ProductSnapshot?.ShippingOptions != null)
            .SelectMany(i => i.ProductSnapshot!.ShippingOptions)
            .Where(o => o.CanShipToDestination)
            .DistinctBy(o => o.Id)
            .ToList();

        // Group shipping options by provider key (case-insensitive)
        var optionsByProvider = allOptions
            .GroupBy(o => o.ProviderKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var allItemsAllowExternalCarriers = request.Items.All(i => i.ProductSnapshot?.AllowExternalCarrierShipping != false);

        foreach (var provider in providers)
        {
            if (!provider.Provider.IsAvailableFor(request))
            {
                continue;
            }

            try
            {
                var providerKey = provider.Metadata.Key;
                var usesLiveRates = provider.Metadata.ConfigCapabilities?.UsesLiveRates == true;

                if (usesLiveRates)
                {
                    if (!allItemsAllowExternalCarriers)
                    {
                        continue;
                    }

                    if (optionsByProvider.TryGetValue(providerKey, out var providerOptions))
                    {
                        // External provider (FedEx, UPS, etc.) - filter by configured service types
                        var serviceTypes = providerOptions
                            .Where(o => !string.IsNullOrEmpty(o.ServiceType))
                            .Select(o => o.ServiceType!)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        if (serviceTypes.Count > 0)
                        {
                            // Call GetRatesForServicesAsync with the enabled service types
                            var quote = await provider.Provider.GetRatesForServicesAsync(
                                request,
                                serviceTypes,
                                providerOptions,
                                cancellationToken);

                            if (quote != null)
                            {
                                quote = await ApplyWarehouseConfigToQuoteAsync(quote, request, providerKey, cancellationToken);
                                if (quote != null)
                                {
                                    quotes.Add(quote);
                                }
                            }
                        }
                    }
                    else
                    {
                        // Live-rate carrier without explicit ShippingOption rows: enforce WarehouseProviderConfig
                        var eligibleWarehouseIds = request.Items
                            .SelectMany(i => i.ProductSnapshot?.WarehouseIds ?? [])
                            .Distinct()
                            .ToList();

                        if (eligibleWarehouseIds.Count == 0)
                        {
                            continue;
                        }

                        var warehouseConfigs = await warehouseProviderConfigService.GetByProviderAsync(providerKey, cancellationToken);
                        var configByWarehouse = (warehouseConfigs ?? [])
                            .ToDictionary(c => c.WarehouseId);

                        WarehouseProviderConfig? effectiveConfig = null;
                        foreach (var whId in eligibleWarehouseIds)
                        {
                            if (configByWarehouse.TryGetValue(whId, out var whConfig))
                            {
                                if (whConfig.IsEnabled)
                                {
                                    effectiveConfig = whConfig;
                                    break;
                                }
                            }
                            else
                            {
                                effectiveConfig = new WarehouseProviderConfig
                                {
                                    WarehouseId = whId,
                                    ProviderKey = providerKey,
                                    IsEnabled = true,
                                    DefaultMarkupPercent = 0
                                };
                                break;
                            }
                        }

                        if (effectiveConfig == null)
                        {
                            continue;
                        }

                        var quote = await provider.Provider.GetRatesForAllServicesAsync(
                            request,
                            effectiveConfig,
                            cancellationToken);

                        if (quote != null)
                        {
                            quotes.Add(quote);
                        }
                    }
                }
                else
                {
                    // Flat rate or other non-live provider
                    var quote = await provider.Provider.GetRatesAsync(request, cancellationToken);
                    if (quote != null)
                    {
                        // Apply warehouse-level markup/exclusions for flat-rate provider
                        quote = await ApplyWarehouseConfigToQuoteAsync(quote, request, providerKey, cancellationToken);
                        if (quote != null)
                        {
                            quotes.Add(quote);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Shipping provider {ProviderKey} failed while retrieving quotes.", provider.Metadata.Key);
            }
        }

        return quotes;
    }

    /// <summary>
    /// Applies per-warehouse markup and exclusions to a flat-rate quote.
    /// </summary>
    private async Task<ShippingRateQuote?> ApplyWarehouseConfigToQuoteAsync(
        ShippingRateQuote quote,
        ShippingQuoteRequest request,
        string providerKey,
        CancellationToken cancellationToken)
    {
        // Build ShippingOptionId → WarehouseId lookup from request items
        var warehouseByOptionId = request.Items
            .Where(i => i.ProductSnapshot?.ShippingOptions != null)
            .SelectMany(i => i.ProductSnapshot!.ShippingOptions)
            .Where(o => o.Id != Guid.Empty && o.WarehouseId.HasValue)
            .DistinctBy(o => o.Id)
            .ToDictionary(o => o.Id, o => o.WarehouseId!.Value);

        if (warehouseByOptionId.Count == 0)
        {
            return quote;
        }

        // Get all warehouse configs for this provider
        var configs = await warehouseProviderConfigService.GetByProviderAsync(providerKey, cancellationToken);
        if (configs is not { Count: > 0 })
        {
            return quote;
        }

        var configByWarehouse = configs.ToDictionary(c => c.WarehouseId);

        var fallbackStoreCurrency = string.IsNullOrWhiteSpace(request.CurrencyCode)
            ? await GetStoreCurrencyCodeAsync(cancellationToken)
            : request.CurrencyCode;

        // Filter and apply markup to each service level
        List<ShippingServiceLevel> filteredLevels = [];
        foreach (var sl in quote.ServiceLevels)
        {
            // Extract ShippingOptionId from ExtendedProperties
            if (sl.ExtendedProperties?.TryGetValue("ShippingOptionId", out var optionIdStr) != true ||
                !Guid.TryParse(optionIdStr, out var optionId))
            {
                filteredLevels.Add(sl);
                continue;
            }

            if (!warehouseByOptionId.TryGetValue(optionId, out var warehouseId) ||
                !configByWarehouse.TryGetValue(warehouseId, out var config))
            {
                filteredLevels.Add(sl);
                continue;
            }

            if (!config.IsEnabled)
            {
                continue;
            }

            if (config.IsServiceExcluded(sl.ServiceCode))
            {
                continue;
            }

            var markup = config.GetMarkupForService(sl.ServiceCode);
            if (markup != 0m)
            {
                var markedUpCost = Math.Max(0m, sl.TotalCost * (1m + (markup / 100m)));
                var roundingCurrency = !string.IsNullOrWhiteSpace(sl.CurrencyCode)
                    ? sl.CurrencyCode
                    : fallbackStoreCurrency;
                filteredLevels.Add(new ShippingServiceLevel
                {
                    ServiceCode = sl.ServiceCode,
                    ServiceName = sl.ServiceName,
                    TotalCost = _currencyService.Round(markedUpCost, roundingCurrency),
                    CurrencyCode = sl.CurrencyCode,
                    TransitTime = sl.TransitTime,
                    EstimatedDeliveryDate = sl.EstimatedDeliveryDate,
                    Description = sl.Description,
                    ServiceType = sl.ServiceType,
                    ExtendedProperties = sl.ExtendedProperties
                });
            }
            else
            {
                filteredLevels.Add(sl);
            }
        }

        if (filteredLevels.Count == 0)
        {
            return null;
        }

        return quote with { ServiceLevels = filteredLevels };
    }

    private async Task<(ShippingQuoteRequest Request, List<BasketError> Errors, IReadOnlyCollection<RegisteredShippingProvider> Providers)> BuildRequestAsync(
        Basket basket,
        IReadOnlyList<LineItem> lineItems,
        string countryCode,
        string? regionCode,
        string storeCurrencyCode,
        CancellationToken cancellationToken)
    {
        List<BasketError> errors = [];

        // Build lookup of provider capabilities (UsesLiveRates) by provider key - only enabled providers
        var providers = await providerRegistry.GetEnabledProvidersAsync(cancellationToken);
        var enabledProviderKeys = providers
            .Select(p => p.Provider.Metadata.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var usesLiveRatesLookup = providers.ToDictionary(
            p => p.Provider.Metadata.Key,
            p => p.Provider.Metadata.ConfigCapabilities.UsesLiveRates,
            StringComparer.OrdinalIgnoreCase);

        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(
            multiStoreService,
            cancellationToken);

        var productIds = lineItems.Select(item => item.ProductId!.Value).Distinct().ToList();

        Dictionary<Guid, Product> products;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            products = await scope.ExecuteWithContextAsync(async db =>
                await db.Products
                    .Include(product => product.ProductRoot)
                        .ThenInclude(pr => pr!.ProductRootWarehouses)
                            .ThenInclude(prw => prw.Warehouse)
                                .ThenInclude(w => w!.ShippingOptions)
                    .Include(product => product.ShippingOptions)
                        .ThenInclude(option => option.Warehouse)
                    .Include(product => product.AllowedShippingOptions)
                        .ThenInclude(option => option.Warehouse)
                    .Include(product => product.ExcludedShippingOptions)
                    .AsSplitQuery()
                    .AsNoTracking()
                    .Where(product => productIds.Contains(product.Id))
                    .ToDictionaryAsync(product => product.Id, cancellationToken));
            scope.Complete();
        }

        List<ShippingQuoteItem> items = [];
        List<ShipmentPackage> packages = [];

        foreach (var lineItem in lineItems)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!products.TryGetValue(lineItem.ProductId!.Value, out var product))
            {
                errors.Add(new BasketError
                {
                    Message = $"Unable to resolve product {lineItem.ProductId} for shipping calculations.",
                    RelatedLineItemId = lineItem.Id,
                    IsShippingError = true
                });
                continue;
            }

            var snapshot = BuildProductSnapshot(
                product,
                countryCode,
                regionCode,
                shippingCostResolver,
                usesLiveRatesLookup,
                enabledProviderKeys,
                allowedWarehouseIds);

            // Get effective packages (variant override or root default)
            var productPackages = GetEffectivePackages(product);
            var quantity = Math.Max(lineItem.Quantity, 1);
            var totalAddonWeight = ShippingGroupMetricsHelper.CalculateLinkedAddonTotalWeight(basket, lineItem, splitRatio: 1m);
            var addonWeightPerUnit = totalAddonWeight > 0m ? totalAddonWeight / quantity : 0m;
            var totalWeightForItem = (productPackages.Sum(p => p.Weight) * quantity) + totalAddonWeight;

            items.Add(new ShippingQuoteItem
            {
                LineItemId = lineItem.Id,
                ProductId = product.Id,
                Quantity = lineItem.Quantity,
                IsShippable = true,
                TotalWeightKg = totalWeightForItem,
                DestinationCost = product.GetShippingAmountForCountry(countryCode, regionCode, shippingCostResolver),
                ProductSnapshot = snapshot
            });

            // Add-on weight is merged into the first physical package for each unit,
            // so carrier requests don't include synthetic extra packages.
            AddPackagesForLineItem(packages, productPackages, quantity, addonWeightPerUnit, cancellationToken);
        }

        var linkedAddons = basket.LineItems
            .Where(addon => addon.LineItemType == LineItemType.Addon &&
                            lineItems.Any(parent => addon.IsAddonLinkedToParent(parent)))
            .ToList();
        var runtimeSettings = _storeSettingsService != null
            ? await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)
            : null;
        var effectiveSettings = runtimeSettings?.Merchello ?? _settings;
        var homeTaxRatesByGroup = await ShippingGroupMetricsHelper.ResolveHomeTaxRatesByGroupAsync(
            basket,
            effectiveSettings,
            taxService,
            cancellationToken);
        var (subtotal, itemsTax) = ShippingGroupMetricsHelper.ComputeBasketLineItemsNetAndTax(
            lineItems.Concat(linkedAddons),
            basket,
            storeCurrencyCode,
            _currencyService,
            effectiveSettings.EnableCrossBorderDynamicVat,
            homeTaxRatesByGroup);

        var request = new ShippingQuoteRequest
        {
            BasketId = basket.Id,
            CountryCode = countryCode,
            RegionCode = regionCode,
            PostalCode = basket.ShippingAddress?.PostalCode,
            City = basket.ShippingAddress?.TownCity,
            DestinationAddress = basket.ShippingAddress,
            CurrencyCode = storeCurrencyCode,
            ItemsSubtotal = subtotal,
            ItemsTax = itemsTax,
            Items = items,
            Packages = packages
        };

        return (request, errors, providers);
    }

    internal static void AddPackagesForLineItem(
        List<ShipmentPackage> packages,
        List<ProductPackage> productPackages,
        int quantity,
        decimal addonWeightPerUnit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (quantity <= 0)
        {
            return;
        }

        if (productPackages.Count == 0)
        {
            if (addonWeightPerUnit <= 0m)
            {
                return;
            }

            if (quantity <= MaxExpandedPackagesPerLineItem &&
                (long)packages.Count + quantity <= MaxPackagesPerShipment)
            {
                for (var qty = 0; qty < quantity; qty++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    packages.Add(new ShipmentPackage(addonWeightPerUnit));
                }
            }
            else
            {
                AddConsolidatedWeightPackage(packages, addonWeightPerUnit * quantity, lengthCm: null, widthCm: null, heightCm: null);
            }

            return;
        }

        var expandedCount = (long)quantity * productPackages.Count;
        var canExpandPerUnit = expandedCount <= MaxExpandedPackagesPerLineItem &&
                               (long)packages.Count + expandedCount <= MaxPackagesPerShipment;

        if (canExpandPerUnit)
        {
            for (var qty = 0; qty < quantity; qty++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                for (var i = 0; i < productPackages.Count; i++)
                {
                    var pkg = productPackages[i];
                    var unitWeight = i == 0 && addonWeightPerUnit > 0m
                        ? pkg.Weight + addonWeightPerUnit
                        : pkg.Weight;

                    packages.Add(new ShipmentPackage(
                        unitWeight,
                        pkg.LengthCm,
                        pkg.WidthCm,
                        pkg.HeightCm));
                }
            }

            return;
        }

        // Consolidate per-template weights so allocations stay bounded while preserving exact total weight.
        if ((long)packages.Count + productPackages.Count <= MaxPackagesPerShipment)
        {
            for (var i = 0; i < productPackages.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pkg = productPackages[i];
                var unitWeight = i == 0 && addonWeightPerUnit > 0m
                    ? pkg.Weight + addonWeightPerUnit
                    : pkg.Weight;

                packages.Add(new ShipmentPackage(
                    unitWeight * quantity,
                    pkg.LengthCm,
                    pkg.WidthCm,
                    pkg.HeightCm));
            }
        }
        else
        {
            var totalLineWeight = (productPackages.Sum(p => p.Weight) + (addonWeightPerUnit > 0m ? addonWeightPerUnit : 0m)) * quantity;
            var firstPkg = productPackages[0];
            AddConsolidatedWeightPackage(packages, totalLineWeight, firstPkg.LengthCm, firstPkg.WidthCm, firstPkg.HeightCm);
        }
    }

    private static void AddConsolidatedWeightPackage(
        List<ShipmentPackage> packages,
        decimal weightKg,
        decimal? lengthCm,
        decimal? widthCm,
        decimal? heightCm)
    {
        if (packages.Count < MaxPackagesPerShipment)
        {
            packages.Add(new ShipmentPackage(weightKg, lengthCm, widthCm, heightCm));
            return;
        }

        // Shipment already at package cap: fold remaining weight into the last package so total weight remains exact.
        var lastIndex = packages.Count - 1;
        var last = packages[lastIndex];
        packages[lastIndex] = new ShipmentPackage(
            last.WeightKg + weightKg,
            last.LengthCm ?? lengthCm,
            last.WidthCm ?? widthCm,
            last.HeightCm ?? heightCm);
    }

    private static ShippingProductSnapshot BuildProductSnapshot(
        Product product,
        string countryCode,
        string? regionCode,
        IShippingCostResolver costResolver,
        Dictionary<string, bool> usesLiveRatesLookup,
        HashSet<string> enabledProviderKeys,
        HashSet<Guid>? allowedWarehouseIds)
    {
        // Get allowed shipping options based on product restrictions, filtering out disabled options, disabled providers, and disallowed store warehouses
        var allowedOptions = product.GetAllowedShippingOptions()
            .Where(o => o.IsEnabled)
            .Where(o => allowedWarehouseIds == null || allowedWarehouseIds.Contains(o.WarehouseId))
            .Where(o => string.Equals(o.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase) ||
                        enabledProviderKeys.Contains(o.ProviderKey));

        // Build lookup for warehouses from ProductRootWarehouses (filtered by store allow-list)
        var warehouseLookup = product.ProductRoot?.ProductRootWarehouses
            .Where(prw => prw.Warehouse != null &&
                          (allowedWarehouseIds == null || allowedWarehouseIds.Contains(prw.Warehouse.Id)))
            .ToDictionary(prw => prw.Warehouse!.Id, prw => prw.Warehouse!)
            ?? [];

        var eligibleWarehouseIds = warehouseLookup.Values
            .Where(w => w.CanServeRegion(countryCode, regionCode))
            .Select(w => w.Id)
            .ToList();

        var options = allowedOptions
            .Select(option =>
            {
                var isExcludedForDestination = option.IsDestinationExcluded(countryCode, regionCode);
                var destinationCost = costResolver.GetTotalShippingCost(option, countryCode, regionCode);

                // Use warehouse with ServiceRegions loaded - option.Warehouse might not have ServiceRegions populated
                // when loaded via ProductRootWarehouses.Warehouse.ShippingOptions path (no cyclic includes allowed)
                var warehouse = option.Warehouse.ServiceRegions.Count > 0
                    ? option.Warehouse
                    : warehouseLookup.GetValueOrDefault(option.WarehouseId) ?? option.Warehouse;
                var canShip = warehouse.CanServeRegion(countryCode, regionCode);

                // Check if provider uses live rates (external API) vs configured costs
                var usesLiveRates = usesLiveRatesLookup.GetValueOrDefault(option.ProviderKey, false);

                // For live-rate providers, they're available if the warehouse can ship to the region
                // For local-rate providers, they need a destination cost OR a price/quantity tier matching this destination
                var hasTierRates = HasTierMatchingDestination(option, countryCode, regionCode);
                var canShipToDestination = !isExcludedForDestination && (usesLiveRates
                    ? canShip  // Live-rate providers calculate costs at runtime
                    : canShip && (destinationCost.HasValue || hasTierRates));  // Local-rate providers need cost or tier configured

                return new ShippingOptionSnapshot
                {
                    Id = option.Id,
                    Name = option.Name,
                    WarehouseId = option.WarehouseId,
                    DaysFrom = option.DaysFrom,
                    DaysTo = option.DaysTo,
                    IsNextDay = option.IsNextDay,
                    FixedCost = option.FixedCost,
                    NextDayCutOffTime = option.NextDayCutOffTime,
                    CanShipToDestination = canShipToDestination,
                    DestinationCost = destinationCost,
                    AllowsDeliveryDateSelection = option.AllowsDeliveryDateSelection,
                    MinDeliveryDays = option.MinDeliveryDays,
                    MaxDeliveryDays = option.MaxDeliveryDays,
                    AllowedDaysOfWeek = option.AllowedDaysOfWeek,
                    IsDeliveryDateGuaranteed = option.IsDeliveryDateGuaranteed,
                    ProviderKey = option.ProviderKey,
                    ServiceType = option.ServiceType,
                    ProviderSettings = option.ProviderSettings,
                    Costs = option.ShippingCosts
                        .Select(cost => new ShippingCostSnapshot
                        {
                            CountryCode = cost.CountryCode,
                            RegionCode = cost.RegionCode,
                            Cost = cost.Cost
                        })
                        .ToList(),
                    WeightTiers = option.WeightTiers
                        .Select(tier => new ShippingWeightTierSnapshot
                        {
                            CountryCode = tier.CountryCode,
                            RegionCode = tier.RegionCode,
                            MinWeightKg = tier.MinWeightKg,
                            MaxWeightKg = tier.MaxWeightKg,
                            Surcharge = tier.Surcharge
                        })
                        .ToList(),
                    PriceTiers = option.PriceTiers
                        .Select(tier => new ShippingPriceTierSnapshot
                        {
                            CountryCode = tier.CountryCode,
                            RegionCode = tier.RegionCode,
                            MinOrderTotal = tier.MinOrderTotal,
                            MaxOrderTotal = tier.MaxOrderTotal,
                            RateMode = tier.RateMode,
                            Rate = tier.Rate,
                            IncludeTaxInThreshold = tier.IncludeTaxInThreshold
                        })
                        .ToList(),
                    QuantityTiers = option.QuantityTiers
                        .Select(tier => new ShippingQuantityTierSnapshot
                        {
                            CountryCode = tier.CountryCode,
                            RegionCode = tier.RegionCode,
                            MinQuantity = tier.MinQuantity,
                            MaxQuantity = tier.MaxQuantity,
                            RateMode = tier.RateMode,
                            Rate = tier.Rate
                        })
                        .ToList(),
                    PostcodeRules = option.PostcodeRules
                        .Select(rule => new ShippingPostcodeRuleSnapshot
                        {
                            CountryCode = rule.CountryCode,
                            Pattern = rule.Pattern,
                            MatchType = rule.MatchType,
                            Action = rule.Action,
                            Surcharge = rule.Surcharge
                        })
                        .ToList()
                };
            })
            .ToList();

        return new ShippingProductSnapshot
        {
            ProductId = product.Id,
            Name = product.Name,
            WeightKg = GetEffectivePackages(product).Sum(p => p.Weight),
            AllowExternalCarrierShipping = product.ProductRoot?.AllowExternalCarrierShipping ?? true,
            WarehouseIds = eligibleWarehouseIds,
            ShippingOptions = options
        };
    }

    /// <summary>
    /// Gets the effective package configurations for a product.
    /// Returns variant's packages if defined, otherwise falls back to root's default packages.
    /// </summary>
    private static List<ProductPackage> GetEffectivePackages(Product product)
    {
        // Use variant packages if defined, otherwise inherit from root
        if (product.PackageConfigurations.Count > 0)
        {
            return product.PackageConfigurations;
        }

        return product.ProductRoot?.DefaultPackageConfigurations ?? [];
    }

    /// <summary>
    /// Safely extracts a decimal value from ExtendedData, handling JSON deserialization edge cases.
    /// </summary>
    private static decimal GetDecimalFromExtendedData(Dictionary<string, object> extendedData, string key)
    {
        if (!extendedData.TryGetValue(key, out var value))
            return 0m;
        try { return Convert.ToDecimal(value.UnwrapJsonElement(), CultureInfo.InvariantCulture); }
        catch { return 0m; }
    }

    private static bool IsDigitalLineItem(LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue("IsDigital", out var value))
        {
            return false;
        }

        var unwrapped = value.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s => bool.TryParse(s, out var parsed) && parsed,
            _ => false
        };
    }

    private static bool HasTierMatchingDestination(ShippingOption option, string countryCode, string? regionCode)
    {
        if (option.PriceTiers.Count == 0 && option.QuantityTiers.Count == 0)
        {
            return false;
        }

        var normalizedCountry = countryCode.Trim();
        var normalizedRegion = string.IsNullOrWhiteSpace(regionCode) ? null : regionCode.Trim();

        static bool MatchesLocation(string tierCountry, string? tierRegion, string destCountry, string? destRegion)
        {
            if (tierCountry == "*")
            {
                return true;
            }

            if (!string.Equals(tierCountry, destCountry, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(tierRegion))
            {
                return true;
            }

            return !string.IsNullOrWhiteSpace(destRegion) &&
                   string.Equals(tierRegion.Trim(), destRegion, StringComparison.OrdinalIgnoreCase);
        }

        return option.PriceTiers.Any(t => MatchesLocation(t.CountryCode, t.RegionCode, normalizedCountry, normalizedRegion)) ||
               option.QuantityTiers.Any(t => MatchesLocation(t.CountryCode, t.RegionCode, normalizedCountry, normalizedRegion));
    }
}
