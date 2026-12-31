using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ProductFeeds.Services;

/// <summary>
/// Shared catalog loading, filtering, pricing, tax, shipping, media prefetch, and resolver execution pipeline
/// used by all product feed channel generators (Google Shopping, OpenAI, and future channels).
/// </summary>
internal sealed class ProductFeedCatalogPipeline(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IExchangeRateCache exchangeRateCache,
    ITaxService taxService,
    IProductFeedResolverRegistry resolverRegistry,
    IProductFeedMediaUrlResolver mediaUrlResolver,
    IShippingOptionEligibilityService shippingOptionEligibilityService,
    IShippingProviderManager shippingProviderManager,
    IHttpContextAccessor httpContextAccessor,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> settings,
    ILogger logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IShippingCostResolver? shippingCostResolver = null,
    ITaxProviderManager? taxProviderManager = null,
    IPriceResolutionService? priceResolutionService = null,
    IMarketService? marketService = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly HashSet<string> TaxExclusiveCountries =
        new(["US", "CA"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AllowedConditions =
        new(["new", "used", "refurbished"], StringComparer.OrdinalIgnoreCase);

    private readonly IShippingCostResolver _shippingCostResolver = shippingCostResolver ?? new ShippingCostResolver();

    internal sealed class PreparedRun
    {
        public required ProductFeed Feed { get; init; }
        public required string Channel { get; init; }
        public required string Format { get; init; }
        public required ProductFeedFilterConfig FilterConfig { get; init; }
        public required ProductFeedOptions Options { get; init; }
        public required ProductFeedAutoDiscountConfig AutoDiscountConfig { get; init; }
        public required Dictionary<int, ProductFeedCustomLabelConfig> LabelsBySlot { get; init; }
        public required List<ProductFeedCustomFieldConfig> SupportedCustomFields { get; init; }
        public required Dictionary<string, IProductFeedValueResolver> ResolversByAlias { get; init; }
        public required MerchelloSettings EffectiveMerchello { get; init; }
        public required StoreSettings EffectiveStore { get; init; }
        public required MerchelloStorePoliciesSettings EffectivePolicies { get; init; }
        public required string BaseUrl { get; init; }
        public required string StoreName { get; init; }
        public required string StoreCurrency { get; init; }
        public required string FeedCurrency { get; init; }
        public required decimal ConversionRate { get; init; }
        public required bool TaxInclusive { get; init; }
        public required bool IncludeTaxInShipping { get; init; }
        public required bool PricesIncludeTax { get; init; }
        public required bool ShippingPricesIncludeTax { get; init; }
        public required bool EnableCrossBorderDynamicVat { get; init; }
        public required string HomeTaxCountryCode { get; init; }
        public required ShippingTaxConfigurationResult ShippingTaxConfig { get; init; }
        public required ShippingTaxConfigurationResult HomeShippingTaxConfig { get; init; }
        public required HashSet<string> EnabledProviderKeys { get; init; }
        public required Dictionary<string, bool> UsesLiveRatesLookup { get; init; }
        public required Dictionary<string, string> ProviderDisplayNames { get; init; }
        public required Dictionary<Guid, int> VariantCountByRoot { get; init; }
        public HashSet<Guid>? AllowedProductRootIds { get; init; }
        public Guid? RestrictedCatalogStoreId { get; init; }
        public HashSet<Guid>? AllowedWarehouseIds { get; init; }
        public required ProductFeedRunContext RunContext { get; init; }
        public Dictionary<Guid, decimal> TaxRatesByGroup { get; } = new();
        public Dictionary<Guid, decimal> HomeTaxRatesByGroup { get; } = new();
        public Dictionary<string, string?> MediaUrlCache { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Shopper prices of the products in the current batch.
        /// </summary>
        public Dictionary<Guid, ResolvedProductPrice> BatchPrices { get; } = new();
    }

    public async Task<PreparedRun> PrepareRunAsync(
        ProductFeed feed,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var channel = ProductFeedChannelCatalog.NormalizeChannel(feed.Channel);
        var format = ProductFeedChannelCatalog.NormalizeFormat(channel, feed.Format);
        var filterConfig = Deserialize(feed.FilterConfigJson, new ProductFeedFilterConfig());
        var customLabels = Deserialize(feed.CustomLabelsJson, new List<ProductFeedCustomLabelConfig>());
        var customFields = Deserialize(feed.CustomFieldsJson, new List<ProductFeedCustomFieldConfig>());
        var autoDiscountConfig = Deserialize(feed.AutoDiscountConfigJson, new ProductFeedAutoDiscountConfig());
        var options = Deserialize(feed.OptionsJson, new ProductFeedOptions());
        options.Google ??= new ProductFeedGoogleOptions();
        options.OpenAi ??= new ProductFeedOpenAiOptions();

        var labelsBySlot = customLabels
            .Where(l => l.Slot >= 0 && l.Slot <= 4)
            .GroupBy(l => l.Slot)
            .Select(gp => gp.First())
            .ToDictionary(x => x.Slot, x => x);

        var resolversByAlias = resolverRegistry.GetResolvers()
            .Where(r => !string.IsNullOrWhiteSpace(r.Alias))
            .GroupBy(r => r.Alias, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToDictionary(r => r.Alias.Trim(), r => r, StringComparer.OrdinalIgnoreCase);

        var supportedCustomFields = new List<ProductFeedCustomFieldConfig>();
        foreach (var customField in customFields)
        {
            var attribute = ProductFeedChannelCatalog.NormalizeAttributeName(customField.Attribute);
            if (string.IsNullOrWhiteSpace(attribute) ||
                !ProductFeedChannelCatalog.IsAllowedCustomAttribute(channel, attribute, options.OpenAi.AllowCustomAttributes))
            {
                warnings.Add($"Unsupported custom field '{customField.Attribute}' was ignored.");
                continue;
            }

            supportedCustomFields.Add(new ProductFeedCustomFieldConfig
            {
                Attribute = attribute,
                SourceType = customField.SourceType,
                StaticValue = customField.StaticValue,
                ResolverAlias = customField.ResolverAlias,
                Args = customField.Args ?? []
            });
        }

        var (effectiveMerchello, effectivePolicies) = await ResolveEffectiveSettingsAsync(cancellationToken);
        var effectiveStore = effectiveMerchello.Store ?? settings.Value.Store ?? new StoreSettings();
        var baseUrl = ResolveBaseUrl(effectiveStore);
        var storeCurrency = effectiveMerchello.StoreCurrencyCode.Trim().ToUpperInvariant();
        var feedCurrency = feed.CurrencyCode.Trim().ToUpperInvariant();
        var storeName = ResolveStoreName(effectiveStore);

        var conversionRate = 1m;
        if (!string.Equals(storeCurrency, feedCurrency, StringComparison.OrdinalIgnoreCase))
        {
            conversionRate = await exchangeRateCache.GetRateAsync(storeCurrency, feedCurrency, cancellationToken) ?? 0m;
            if (conversionRate <= 0m)
            {
                throw new InvalidOperationException(
                    $"Missing exchange rate from {storeCurrency} to {feedCurrency} for feed '{feed.Name}'.");
            }
        }

        var enabledProviders = await shippingProviderManager.GetEnabledProvidersAsync(cancellationToken);
        var enabledProviderKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "flat-rate" };
        var usesLiveRatesLookup = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { ["flat-rate"] = false };
        var providerDisplayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["flat-rate"] = "Flat Rate" };

        foreach (var provider in enabledProviders)
        {
            var providerKey = provider.Metadata.Key;
            enabledProviderKeys.Add(providerKey);
            usesLiveRatesLookup[providerKey] = provider.Metadata.ConfigCapabilities.UsesLiveRates;
            providerDisplayNames[providerKey] = provider.DisplayName;
        }

        var taxInclusive = feed.IncludeTaxInPrice ?? !TaxExclusiveCountries.Contains(feed.CountryCode);
        var includeTaxInShipping = options.IncludeTaxInShipping ?? taxInclusive;
        var pricesIncludeTax = effectiveMerchello.PricesIncludeTax;
        var market = marketService != null
            ? await marketService.ResolveMarketForCountryAsync(feed.CountryCode, cancellationToken)
            : null;
        var shippingPricesIncludeTax = market?.ShippingPricesIncludeTax ?? effectiveMerchello.ShippingPricesIncludeTax;
        var enableCrossBorderDynamicVat = effectiveMerchello.GetCrossBorderHomeTaxCountryCode() != null;
        var homeTaxCountryCode = !string.IsNullOrWhiteSpace(effectiveMerchello.HomeTaxCountryCode)
            ? effectiveMerchello.HomeTaxCountryCode.Trim().ToUpperInvariant()
            : (!string.IsNullOrWhiteSpace(effectiveMerchello.DefaultShippingCountry)
                ? effectiveMerchello.DefaultShippingCountry.Trim().ToUpperInvariant()
                : Constants.FallbackCountryCode);

        var needsTargetShippingTax = includeTaxInShipping ||
                                     (shippingPricesIncludeTax && !enableCrossBorderDynamicVat);
        var shippingTaxConfig = ShippingTaxConfigurationResult.NotTaxed();
        if (needsTargetShippingTax && taxProviderManager != null)
        {
            try
            {
                shippingTaxConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(
                    feed.CountryCode,
                    null,
                    cancellationToken) ?? ShippingTaxConfigurationResult.NotTaxed();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to resolve shipping tax configuration for feed {FeedId}; shipping rates will exclude tax.", feed.Id);
            }
        }

        var homeShippingTaxConfig = ShippingTaxConfigurationResult.NotTaxed();
        if (shippingPricesIncludeTax && enableCrossBorderDynamicVat && taxProviderManager != null)
        {
            if (needsTargetShippingTax && string.Equals(homeTaxCountryCode, feed.CountryCode, StringComparison.OrdinalIgnoreCase))
            {
                homeShippingTaxConfig = shippingTaxConfig;
            }
            else
            {
                try
                {
                    homeShippingTaxConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(
                        homeTaxCountryCode,
                        null,
                        cancellationToken) ?? ShippingTaxConfigurationResult.NotTaxed();
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to resolve home shipping tax configuration for feed {FeedId}; gross shipping VAT back-out will default to zero.", feed.Id);
                }
            }
        }

        Dictionary<Guid, int> variantCountByRoot;
        HashSet<Guid>? allowedProductRootIds = null;
        Guid? restrictedCatalogStoreId = null;
        HashSet<Guid>? allowedWarehouseIds = null;
        Dictionary<Guid, Dictionary<Guid, (int AvailableStock, bool IsTracked, bool CanBackorder)>> explodedBundleStock;
        using (var countScope = efCoreScopeProvider.CreateScope())
        {
            (variantCountByRoot, allowedProductRootIds, restrictedCatalogStoreId, allowedWarehouseIds, explodedBundleStock) = await countScope.ExecuteWithContextAsync(async db =>
            {
                var counts = await db.Products
                    .AsNoTracking()
                    .GroupBy(p => p.ProductRootId)
                    .Select(g => new { RootId = g.Key, Count = g.Count() })
                    .ToDictionaryAsync(x => x.RootId, x => x.Count, cancellationToken);

                HashSet<Guid>? allowed = null;
                Guid? restrictedStoreId = null;
                HashSet<Guid>? allowedWarehouses = null;
                Guid? effectiveStoreId = feed.StoreId.HasValue && feed.StoreId.Value != Guid.Empty
                    ? feed.StoreId.Value
                    : await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => s.IsDefault)
                        .Select(s => (Guid?)s.Id)
                        .FirstOrDefaultAsync(cancellationToken);

                if (effectiveStoreId.HasValue && effectiveStoreId.Value != Guid.Empty)
                {
                    var storeFlags = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => s.Id == effectiveStoreId.Value)
                        .Select(s => new { s.RestrictCatalogToAssignedProducts, s.RestrictWarehousesToAssigned })
                        .FirstOrDefaultAsync(cancellationToken);

                    if (storeFlags?.RestrictCatalogToAssignedProducts == true)
                    {
                        restrictedStoreId = effectiveStoreId.Value;
                        var hasAssignedProducts = await db.MerchelloStoreProducts
                            .AsNoTracking()
                            .AnyAsync(sp => sp.StoreId == effectiveStoreId.Value, cancellationToken);
                        if (!hasAssignedProducts)
                        {
                            allowed = [];
                        }
                    }

                    if (storeFlags?.RestrictWarehousesToAssigned == true)
                    {
                        allowedWarehouses = (await db.MerchelloStoreWarehouses
                            .AsNoTracking()
                            .Where(sw => sw.StoreId == effectiveStoreId.Value)
                            .Select(sw => sw.WarehouseId)
                            .ToListAsync(cancellationToken)).ToHashSet();
                    }
                }

                var bundleStock = await LoadExplodedBundleStockAsync(db, allowed, restrictedStoreId, allowedWarehouses, cancellationToken);
                return (counts, allowed, restrictedStoreId, allowedWarehouses, bundleStock);
            });
            countScope.Complete();
        }

        var runContext = new ProductFeedRunContext
        {
            Feed = feed,
            Options = options,
            StoreSettings = effectiveMerchello,
            StoreCurrencyCode = storeCurrency,
            FeedCurrencyCode = feedCurrency,
            ConversionRate = conversionRate,
            TaxInclusive = taxInclusive,
            LowStockThreshold = Math.Max(1, effectiveMerchello.LowStockThreshold),
            GeneratedAtUtc = DateTime.UtcNow
        };
        if (allowedWarehouseIds != null)
        {
            runContext.SetState(ProductFeedValueHelpers.AllowedWarehouseIdsStateKey, allowedWarehouseIds);
        }
        if (explodedBundleStock.Count > 0)
        {
            runContext.SetState(ProductFeedValueHelpers.ExplodedBundleStockStateKey, explodedBundleStock);
        }

        await PreloadReferencedResolversAsync(
            runContext,
            labelsBySlot.Values,
            supportedCustomFields,
            resolversByAlias,
            warnings,
            cancellationToken);

        return new PreparedRun
        {
            Feed = feed,
            Channel = channel,
            Format = format,
            FilterConfig = filterConfig,
            Options = options,
            AutoDiscountConfig = autoDiscountConfig,
            LabelsBySlot = labelsBySlot,
            SupportedCustomFields = supportedCustomFields,
            ResolversByAlias = resolversByAlias,
            EffectiveMerchello = effectiveMerchello,
            EffectiveStore = effectiveStore,
            EffectivePolicies = effectivePolicies,
            BaseUrl = baseUrl,
            StoreName = storeName,
            StoreCurrency = storeCurrency,
            FeedCurrency = feedCurrency,
            ConversionRate = conversionRate,
            TaxInclusive = taxInclusive,
            IncludeTaxInShipping = includeTaxInShipping,
            PricesIncludeTax = pricesIncludeTax,
            ShippingPricesIncludeTax = shippingPricesIncludeTax,
            EnableCrossBorderDynamicVat = enableCrossBorderDynamicVat,
            HomeTaxCountryCode = homeTaxCountryCode,
            ShippingTaxConfig = shippingTaxConfig,
            HomeShippingTaxConfig = homeShippingTaxConfig,
            EnabledProviderKeys = enabledProviderKeys,
            UsesLiveRatesLookup = usesLiveRatesLookup,
            ProviderDisplayNames = providerDisplayNames,
            VariantCountByRoot = variantCountByRoot,
            AllowedProductRootIds = allowedProductRootIds,
            RestrictedCatalogStoreId = restrictedCatalogStoreId,
            AllowedWarehouseIds = allowedWarehouseIds,
            RunContext = runContext
        };
    }

    public async Task<List<Product>> QueryProductBatchAsync(
        ProductFeedFilterConfig filterConfig,
        Guid? lastProductId,
        int batchSize,
        CancellationToken cancellationToken,
        HashSet<Guid>? allowedProductRootIds = null,
        HashSet<Guid>? allowedWarehouseIds = null,
        Guid? restrictedCatalogStoreId = null)
    {
        if (allowedProductRootIds is { Count: 0 })
        {
            return [];
        }

        using var batchScope = efCoreScopeProvider.CreateScope();
        var batch = await batchScope.ExecuteWithContextAsync(async db =>
        {
            var nowUtc = DateTime.UtcNow;
            IQueryable<Product> query = db.Products
                .AsNoTracking()
                .Where(p => !p.RemoveFromFeed &&
                            p.ProductRoot.Status == ProductStatus.Active &&
                            (p.ProductRoot.PublishAtUtc == null || p.ProductRoot.PublishAtUtc <= nowUtc) &&
                            (p.ProductRoot.UnpublishAtUtc == null || p.ProductRoot.UnpublishAtUtc > nowUtc));

            if (restrictedCatalogStoreId.HasValue && restrictedCatalogStoreId.Value != Guid.Empty)
            {
                var storeId = restrictedCatalogStoreId.Value;
                query = query.Where(p =>
                    db.MerchelloStoreProducts.Any(sp => sp.StoreId == storeId && sp.ProductRootId == p.ProductRootId));
            }
            else if (allowedProductRootIds != null)
            {
                var allowedList = allowedProductRootIds.ToList();
                query = query.Where(p => allowedList.Contains(p.ProductRootId));
            }

            if (filterConfig.ProductTypeIds.Count > 0)
            {
                var typeIds = filterConfig.ProductTypeIds;
                query = query.Where(p => typeIds.Contains(p.ProductRoot.ProductTypeId));
            }

            if (filterConfig.CollectionIds.Count > 0)
            {
                var collectionIds = filterConfig.CollectionIds;
                query = query.Where(p => p.ProductRoot.Collections.Any(c => collectionIds.Contains(c.Id)));
            }

            if (filterConfig.WarehouseIds.Count > 0)
            {
                var warehouseIds = allowedWarehouseIds != null
                    ? filterConfig.WarehouseIds.Where(allowedWarehouseIds.Contains).ToList()
                    : filterConfig.WarehouseIds;
                if (warehouseIds.Count == 0)
                {
                    return [];
                }

                query = query.Where(p => p.ProductRoot.ProductRootWarehouses.Any(w => warehouseIds.Contains(w.WarehouseId)));
            }

            if (filterConfig.ExcludeDigitalProducts)
            {
                query = query.Where(p => !p.ProductRoot.IsDigitalProduct);
            }

            if (filterConfig.ExcludeHiddenFromSearch)
            {
                query = query.Where(p => !p.ProductRoot.NoIndex);
            }

            var isSqlite = db.Database.IsSqlite();

            if (filterConfig.OnlyOnSale)
            {
                var saleNowUtc = DateTime.UtcNow;
                query = isSqlite
                    ? query.Where(p =>
                        p.OnSale &&
                        p.PreviousPrice != null &&
                        (double)p.PreviousPrice > (double)p.Price &&
                        (p.SaleStartUtc == null || p.SaleStartUtc <= saleNowUtc) &&
                        (p.SaleEndUtc == null || p.SaleEndUtc >= saleNowUtc))
                    : query.Where(p =>
                        p.OnSale &&
                        p.PreviousPrice != null &&
                        p.PreviousPrice > p.Price &&
                        (p.SaleStartUtc == null || p.SaleStartUtc <= saleNowUtc) &&
                        (p.SaleEndUtc == null || p.SaleEndUtc >= saleNowUtc));
            }

            if (filterConfig.MinPrice.HasValue)
            {
                var saleNow = DateTime.UtcNow;
                if (isSqlite)
                {
                    var minPrice = (double)filterConfig.MinPrice.Value;
                    query = query.Where(p =>
                        (p.OnSale && p.PreviousPrice != null && (double)p.PreviousPrice.Value > (double)p.Price &&
                         ((p.SaleStartUtc != null && p.SaleStartUtc > saleNow) || (p.SaleEndUtc != null && p.SaleEndUtc < saleNow))
                            ? (double)p.PreviousPrice.Value
                            : (double)p.Price) >= minPrice);
                }
                else
                {
                    var minPrice = filterConfig.MinPrice.Value;
                    query = query.Where(p =>
                        (p.OnSale && p.PreviousPrice != null && p.PreviousPrice.Value > p.Price &&
                         ((p.SaleStartUtc != null && p.SaleStartUtc > saleNow) || (p.SaleEndUtc != null && p.SaleEndUtc < saleNow))
                            ? p.PreviousPrice.Value
                            : p.Price) >= minPrice);
                }
            }

            if (filterConfig.MaxPrice.HasValue)
            {
                var saleNow = DateTime.UtcNow;
                if (isSqlite)
                {
                    var maxPrice = (double)filterConfig.MaxPrice.Value;
                    query = query.Where(p =>
                        (p.OnSale && p.PreviousPrice != null && (double)p.PreviousPrice.Value > (double)p.Price &&
                         ((p.SaleStartUtc != null && p.SaleStartUtc > saleNow) || (p.SaleEndUtc != null && p.SaleEndUtc < saleNow))
                            ? (double)p.PreviousPrice.Value
                            : (double)p.Price) <= maxPrice);
                }
                else
                {
                    var maxPrice = filterConfig.MaxPrice.Value;
                    query = query.Where(p =>
                        (p.OnSale && p.PreviousPrice != null && p.PreviousPrice.Value > p.Price &&
                         ((p.SaleStartUtc != null && p.SaleStartUtc > saleNow) || (p.SaleEndUtc != null && p.SaleEndUtc < saleNow))
                            ? p.PreviousPrice.Value
                            : p.Price) <= maxPrice);
                }
            }

            foreach (var group in filterConfig.FilterValueGroups)
            {
                if (group.FilterIds.Count == 0)
                {
                    continue;
                }

                var groupId = group.FilterGroupId;
                var filterIds = group.FilterIds;
                query = query.Where(p => p.Filters.Any(f =>
                    f.ProductFilterGroupId == groupId &&
                    filterIds.Contains(f.Id)));
            }

            if (lastProductId.HasValue)
            {
                var cursor = lastProductId.Value;
                query = query.Where(p => p.Id.CompareTo(cursor) > 0);
            }

            return await query
                .OrderBy(p => p.Id)
                .Take(batchSize)
                .Include(p => p.Filters)
                    .ThenInclude(f => f.ParentGroup)
                .Include(p => p.ProductWarehouses)
                .Include(p => p.AllowedShippingOptions)
                .Include(p => p.ExcludedShippingOptions)
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr.ProductType)
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr.Collections)
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr.ProductRootWarehouses)
                        .ThenInclude(prw => prw.Warehouse)
                            .ThenInclude(w => w!.Supplier)
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr.ProductRootWarehouses)
                        .ThenInclude(prw => prw.Warehouse)
                            .ThenInclude(w => w!.ShippingOptions)
                .AsSplitQuery()
                .ToListAsync(cancellationToken);
        });
        batchScope.Complete();
        return batch ?? [];
    }

    public void PreloadBatchMediaUrls(PreparedRun run, IReadOnlyList<Product> batch)
    {
        if (run.MediaUrlCache.Count > 50_000)
        {
            run.MediaUrlCache.Clear();
        }

        List<string> uncachedRefs = [];
        foreach (var product in batch)
        {
            CollectUncachedImageRefs(product.Images, run.MediaUrlCache, uncachedRefs);
            if (!product.ExcludeRootProductImages)
            {
                CollectUncachedImageRefs(product.ProductRoot.RootImages, run.MediaUrlCache, uncachedRefs);
            }
        }

        if (uncachedRefs.Count > 0)
        {
            mediaUrlResolver.PreloadMediaUrls(uncachedRefs);
        }
    }

    /// <summary>
    /// Resolves what a new shopper from the feed's country pays in the feed's currency, for a whole batch at once, with
    /// the same service as the shop and the checkout.
    /// </summary>
    public async Task PreloadBatchPricesAsync(
        PreparedRun run,
        IReadOnlyList<Product> batch,
        CancellationToken cancellationToken)
    {
        run.BatchPrices.Clear();
        if (priceResolutionService == null || batch.Count == 0)
        {
            return;
        }

        var nowUtc = DateTime.UtcNow;
        var requests = batch.Select(product =>
        {
            var sale = product.GetEffectiveSalePricing(nowUtc);
            return new PriceResolutionRequest
            {
                ProductId = product.Id,
                BasePriceInStoreCurrency = sale.EffectivePrice,
                CompareAtPriceInStoreCurrency = sale.CompareAtPrice,
                StoreCurrencyCode = run.StoreCurrency,
                TargetCurrencyCode = run.FeedCurrency,
                CountryCode = run.Feed.CountryCode,
                StorePricesIncludeTax = run.PricesIncludeTax
            };
        }).ToList();

        var resolved = await priceResolutionService.ResolveProductPricesWithTiersBatchAsync(requests, cancellationToken);
        foreach (var (productId, price) in resolved)
        {
            run.BatchPrices[productId] = price.UnitPrice;
        }
    }

    /// <summary>
    /// The price amounts of one variant. A price list or Market formula gives a final amount in the feed currency. Any
    /// other price stays in the store currency and is converted after tax, so that it is rounded once.
    /// </summary>
    private readonly record struct FeedPrice(
        decimal Unit,
        decimal? CompareAt,
        bool IsInFeedCurrency,
        bool PricesIncludeTax,
        Guid? PriceListId)
    {
        public decimal GetConversionRate(PreparedRun run) => IsInFeedCurrency ? 1m : run.ConversionRate;
    }

    private static FeedPrice ResolveFeedPrice(PreparedRun run, Product product, DateTime nowUtc)
    {
        var sale = product.GetEffectiveSalePricing(nowUtc);
        if (!run.BatchPrices.TryGetValue(product.Id, out var resolved))
        {
            return new FeedPrice(sale.EffectivePrice, sale.CompareAtPrice, IsInFeedCurrency: false, run.PricesIncludeTax, null);
        }

        if (!resolved.IsFixedPresentmentOverride)
        {
            return new FeedPrice(sale.EffectivePrice, sale.CompareAtPrice, IsInFeedCurrency: false, resolved.PricesIncludeTax, null);
        }

        return new FeedPrice(
            resolved.UnitPrice,
            resolved.CompareAtPrice,
            string.Equals(resolved.CurrencyCode, run.FeedCurrency, StringComparison.OrdinalIgnoreCase),
            resolved.PricesIncludeTax,
            resolved.PriceListId);
    }

    public async Task<ProductFeedResolvedItem?> BuildResolvedItemAsync(
        PreparedRun run,
        Product product,
        List<string> warnings,
        bool forcePlainTextDescription,
        CancellationToken cancellationToken,
        int maxTitleLength = 150,
        int maxDescriptionLength = 5000)
    {
        var root = product.ProductRoot;
        var feed = run.Feed;
        var options = run.Options;

        var availability = ProductFeedValueHelpers.ResolveAvailability(
            product,
            root,
            feed.CountryCode,
            options.ScopeStockToTargetCountry,
            run.RunContext);

        if (run.FilterConfig.ExcludeOutOfStock &&
            string.Equals(availability, "out_of_stock", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? availabilityDate = null;
        if ((string.Equals(availability, "preorder", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(availability, "backorder", StringComparison.OrdinalIgnoreCase)) &&
            product.ExpectedReleaseDateUtc.HasValue)
        {
            var rawRelease = product.ExpectedReleaseDateUtc.Value;
            var releaseUtc = rawRelease.Kind == DateTimeKind.Local
                ? rawRelease.ToUniversalTime()
                : DateTime.SpecifyKind(rawRelease, DateTimeKind.Utc);
            availabilityDate = releaseUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        }

        var itemId = ResolveItemId(product, options.ProductIdSource);
        var isMultiVariant = run.VariantCountByRoot.TryGetValue(product.ProductRootId, out var rootCount) && rootCount > 1;
        var groupId = isMultiVariant ? product.ProductRootId.ToString() : null;
        // OpenAI requires group_id to be distinct from item_id
        if (groupId != null && string.Equals(groupId, itemId, StringComparison.OrdinalIgnoreCase))
        {
            groupId = $"grp-{product.ProductRootId:N}";
        }

        var title = ResolveTitle(product, root, options, maxTitleLength) ?? itemId;
        var description = ResolveDescription(product, root, options, forcePlainTextDescription, maxDescriptionLength) ?? title;

        var rawLink = BuildProductLink(run.BaseUrl, root.RootUrl, product.Url);
        if (string.IsNullOrWhiteSpace(rawLink))
        {
            warnings.Add($"Product {product.Id} has no resolvable link.");
            rawLink = run.BaseUrl;
        }

        var defaultCountry = run.EffectiveMerchello.DefaultShippingCountry;
        if (!string.IsNullOrWhiteSpace(run.Feed.CountryCode) &&
            !string.Equals(run.Feed.CountryCode.Trim(), defaultCountry?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            rawLink = ProductFeedValueHelpers.AppendShippingCountry(rawLink, run.Feed.CountryCode);
        }

        var link = ProductFeedValueHelpers.AppendUtmParameters(rawLink, options.UtmSource, options.UtmMedium, options.UtmCampaign) ?? rawLink;

        var maxAdditional = options.IncludeAdditionalImages ? Math.Clamp(options.MaxAdditionalImages, 0, 10) : 0;
        var (imageLink, additionalImageLinks) = ResolveImageLinks(run.BaseUrl, product, root, run.MediaUrlCache, maxAdditional);
        if (string.IsNullOrWhiteSpace(imageLink))
        {
            warnings.Add($"Product {product.Id} has no image link.");
        }

        var condition = NormalizeCondition(
            FirstNonEmpty(product.ShoppingFeedCondition, root.ShoppingFeedCondition, options.DefaultCondition, "new"),
            product.Id,
            warnings);

        var brand = ResolveBrand(product, root, run.StoreName, options);
        var mpn = ResolveMpn(product, options.MpnSource);
        var gtin = string.IsNullOrWhiteSpace(product.Gtin) ? null : product.Gtin.Trim();

        var nowUtc = DateTime.UtcNow;
        var feedPrice = ResolveFeedPrice(run, product, nowUtc);
        var displayRate = run.ConversionRate;
        var unitPriceInStoreCurrency = feedPrice.IsInFeedCurrency
            ? currencyService.Round(feedPrice.Unit / displayRate, run.StoreCurrency)
            : feedPrice.Unit;
        var productTaxRate = await ResolveProductTaxRateAsync(run, root.TaxGroupId, feedPrice.PricesIncludeTax, cancellationToken);
        var homeProductTaxRate = await ResolveHomeProductTaxRateAsync(run, root.TaxGroupId, feedPrice.PricesIncludeTax, cancellationToken);
        var (currentFormatted, currentConverted) = FormatCatalogPrice(
            run,
            feedPrice,
            feedPrice.Unit,
            homeProductTaxRate,
            productTaxRate);
        var hasValidSale = options.IncludeSalePrice && feedPrice.CompareAt > feedPrice.Unit;
        string regularPriceFormatted;
        decimal regularPriceConverted;
        string? salePriceFormatted = null;
        decimal? salePriceConverted = null;
        string? salePriceEffectiveDate = null;

        if (hasValidSale)
        {
            var (prevFormatted, prevConverted) = FormatCatalogPrice(
                run,
                feedPrice,
                feedPrice.CompareAt!.Value,
                homeProductTaxRate,
                productTaxRate);
            if (prevConverted > currentConverted)
            {
                regularPriceFormatted = prevFormatted;
                regularPriceConverted = prevConverted;
                salePriceFormatted = currentFormatted;
                salePriceConverted = currentConverted;
                // The dates belong to the sale of the product. A price list has its own compare-at price.
                salePriceEffectiveDate = feedPrice.PriceListId.HasValue
                    ? null
                    : ProductSalePricingExtensions.FormatSalePriceEffectiveDate(
                        product.OnSale,
                        product.Price,
                        product.PreviousPrice,
                        product.SaleStartUtc,
                        product.SaleEndUtc,
                        nowUtc);
            }
            else
            {
                // Currency conversion/rounding collapsed sale price onto regular price — omit sale_price.
                hasValidSale = false;
                regularPriceFormatted = currentFormatted;
                regularPriceConverted = currentConverted;
            }
        }
        else
        {
            regularPriceFormatted = currentFormatted;
            regularPriceConverted = currentConverted;
        }

        var embeddedTaxRate = run.EnableCrossBorderDynamicVat ? homeProductTaxRate : productTaxRate;
        var netUnitPrice = NormalizeCatalogAmountToNet(unitPriceInStoreCurrency, feedPrice.PricesIncludeTax, embeddedTaxRate);

        // Google Automatic Discounts (COGS + min price)
        string? cogsFormatted = null;
        string? autoPricingMinPriceFormatted = null;
        if (run.Channel == Constants.ProductFeedChannels.GoogleShopping &&
            run.AutoDiscountConfig.IsEnabled &&
            product.CostOfGoods > 0m &&
            unitPriceInStoreCurrency > 0m)
        {
            var cogsRatio = netUnitPrice > 0m ? product.CostOfGoods / netUnitPrice : 0m;
            if (cogsRatio >= 0.05m && cogsRatio <= 0.95m)
            {
                // Google requires COGS tax-exclusive; compute profit margin on matching net basis
                (cogsFormatted, _) = FormatPrice(product.CostOfGoods, productTaxRate, taxInclusive: false, run.ConversionRate, run.FeedCurrency);
                var profitMargin = netUnitPrice - product.CostOfGoods;
                var minPriceNet = product.CostOfGoods + profitMargin * (run.AutoDiscountConfig.MinProfitMarginPercent / 100m);
                (autoPricingMinPriceFormatted, _) = FormatPrice(minPriceNet, productTaxRate, run.TaxInclusive, run.ConversionRate, run.FeedCurrency);
            }
        }

        var color = FirstNonEmpty(
            product.ShoppingFeedColour,
            ProductFeedValueHelpers.InferVariantOptionValue(product, root, "colour"),
            ProductFeedValueHelpers.InferVariantOptionValue(product, root, "color"));
        var material = FirstNonEmpty(
            product.ShoppingFeedMaterial,
            ProductFeedValueHelpers.InferVariantOptionValue(product, root, "material"));
        var size = FirstNonEmpty(
            product.ShoppingFeedSize,
            ProductFeedValueHelpers.InferVariantOptionValue(product, root, "size"));

        var variantDict = isMultiVariant
            ? ProductFeedValueHelpers.ExtractVariantDictionary(product, root)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var totalWeightKg = ProductFeedValueHelpers.ResolveTotalWeightKg(product, root);
        decimal? weightConverted = null;
        var weightUnit = ProductFeedValueHelpers.NormalizeWeightUnit(options.WeightUnit);
        if (options.IncludeShippingWeight && totalWeightKg.HasValue)
        {
            (weightConverted, weightUnit) = ProductFeedValueHelpers.ConvertWeight(totalWeightKg.Value, weightUnit);
        }

        var dimensionUnit = ProductFeedValueHelpers.NormalizeDimensionUnit(options.DimensionUnit);
        decimal? pkgLen = null;
        decimal? pkgWidth = null;
        decimal? pkgHeight = null;
        if (options.IncludeDimensions)
        {
            var (lenCm, widthCm, heightCm) = ProductFeedValueHelpers.ResolvePrimaryDimensionsCm(product, root);
            if (lenCm.HasValue) pkgLen = ProductFeedValueHelpers.ConvertDimension(lenCm.Value, dimensionUnit).Value;
            if (widthCm.HasValue) pkgWidth = ProductFeedValueHelpers.ConvertDimension(widthCm.Value, dimensionUnit).Value;
            if (heightCm.HasValue) pkgHeight = ProductFeedValueHelpers.ConvertDimension(heightCm.Value, dimensionUnit).Value;
        }

        var (shippingLabel, shippingRates) = ResolveShippingDetails(
            run,
            product,
            totalWeightKg,
            unitPriceInStoreCurrency,
            feedPrice.PricesIncludeTax,
            productTaxRate,
            homeProductTaxRate);

        var productTypePath = ResolveProductTypePath(root);
        var productCategory = FirstNonEmpty(root.GoogleShoppingFeedCategory, options.DefaultProductCategory);
        var sellableStock = options.IncludeInventoryQuantity
            ? ProductFeedValueHelpers.ResolveSellableStock(product, root, feed.CountryCode, options.ScopeStockToTargetCountry, run.RunContext)
            : null;

        var resolverContext = new ProductFeedResolverContext
        {
            Product = product,
            ProductRoot = root,
            Feed = feed,
            RunContext = run.RunContext,
            Price = new ProductFeedResolvedPrice
            {
                UnitPrice = feedPrice.Unit * feedPrice.GetConversionRate(run),
                CompareAtPrice = feedPrice.CompareAt > feedPrice.Unit ? feedPrice.CompareAt * feedPrice.GetConversionRate(run) : null,
                UnitPriceInStoreCurrency = unitPriceInStoreCurrency,
                NetUnitPriceInStoreCurrency = netUnitPrice,
                PricesIncludeTax = feedPrice.PricesIncludeTax,
                PriceListId = feedPrice.PriceListId
            }
        };

        var resolvedLabels = new List<ProductFeedResolvedCustomLabel>();
        for (var slot = 0; slot <= 4; slot++)
        {
            if (!run.LabelsBySlot.TryGetValue(slot, out var labelConfig))
            {
                continue;
            }

            var value = await ResolveConfiguredValueAsync(
                labelConfig.SourceType,
                labelConfig.StaticValue,
                labelConfig.ResolverAlias,
                labelConfig.Args ?? [],
                resolverContext,
                run.ResolversByAlias,
                warnings,
                cancellationToken);

            var trimmed = value?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                var key = !string.IsNullOrWhiteSpace(labelConfig.Key)
                    ? ProductFeedChannelCatalog.NormalizeAttributeName(labelConfig.Key)
                    : $"custom_label_{slot}";
                resolvedLabels.Add(new ProductFeedResolvedCustomLabel
                {
                    Slot = slot,
                    Key = string.IsNullOrWhiteSpace(key) ? $"custom_label_{slot}" : key,
                    Value = trimmed
                });
            }
        }

        var resolvedFields = new List<ProductFeedResolvedCustomField>();
        foreach (var customField in run.SupportedCustomFields)
        {
            var value = await ResolveConfiguredValueAsync(
                customField.SourceType,
                customField.StaticValue,
                customField.ResolverAlias,
                customField.Args ?? [],
                resolverContext,
                run.ResolversByAlias,
                warnings,
                cancellationToken);

            var trimmed = value?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                resolvedFields.Add(new ProductFeedResolvedCustomField
                {
                    Attribute = customField.Attribute,
                    Value = trimmed
                });
            }
        }

        return new ProductFeedResolvedItem
        {
            ProductId = product.Id,
            ProductRootId = product.ProductRootId,
            ItemId = itemId,
            IsMultiVariant = isMultiVariant,
            GroupId = groupId,
            Title = title,
            Description = description,
            Link = link,
            ImageLink = imageLink,
            AdditionalImageLinks = additionalImageLinks,
            Availability = availability,
            AvailabilityDate = availabilityDate,
            SellableStock = sellableStock,
            Condition = condition,
            Brand = brand,
            Gtin = gtin,
            Mpn = mpn,
            ProductCategory = productCategory,
            ProductTypePath = productTypePath,
            RegularPriceFormatted = regularPriceFormatted,
            RegularPriceConverted = regularPriceConverted,
            HasValidSale = hasValidSale,
            SalePriceFormatted = salePriceFormatted,
            SalePriceConverted = salePriceConverted,
            SalePriceEffectiveDate = salePriceEffectiveDate,
            CostOfGoodsFormatted = cogsFormatted,
            AutoPricingMinPriceFormatted = autoPricingMinPriceFormatted,
            Color = color,
            Material = material,
            Size = size,
            VariantDict = variantDict,
            WeightConverted = weightConverted,
            WeightUnit = weightUnit,
            PackageLengthConverted = pkgLen,
            PackageWidthConverted = pkgWidth,
            PackageHeightConverted = pkgHeight,
            DimensionUnit = dimensionUnit,
            ProductWidthRaw = FirstNonEmpty(product.ShoppingFeedWidth),
            ProductHeightRaw = FirstNonEmpty(product.ShoppingFeedHeight),
            ShippingLabel = options.IncludeShippingLabel ? shippingLabel : null,
            ShippingRates = options.IncludeShippingRates ? shippingRates : [],
            CustomLabels = resolvedLabels,
            CustomFields = resolvedFields
        };
    }

    private async Task PreloadReferencedResolversAsync(
        ProductFeedRunContext runContext,
        IEnumerable<ProductFeedCustomLabelConfig> labels,
        IEnumerable<ProductFeedCustomFieldConfig> fields,
        IReadOnlyDictionary<string, IProductFeedValueResolver> resolversByAlias,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var argSetsByAlias = new Dictionary<string, List<IReadOnlyDictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);

        void Track(string sourceType, string? alias, Dictionary<string, string>? args)
        {
            if (!string.Equals(sourceType, "resolver", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(alias))
            {
                return;
            }

            var trimmedAlias = alias.Trim();
            if (!argSetsByAlias.TryGetValue(trimmedAlias, out var list))
            {
                list = [];
                argSetsByAlias[trimmedAlias] = list;
            }

            list.Add(args ?? new Dictionary<string, string>());
        }

        foreach (var label in labels) Track(label.SourceType, label.ResolverAlias, label.Args);
        foreach (var field in fields) Track(field.SourceType, field.ResolverAlias, field.Args);

        foreach (var (alias, argSets) in argSetsByAlias)
        {
            if (!resolversByAlias.TryGetValue(alias, out var resolver) ||
                resolver is not IProductFeedPreloadableResolver preloadable)
            {
                continue;
            }

            try
            {
                await preloadable.PreloadAsync(runContext, argSets, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Product feed resolver '{ResolverAlias}' preload failed for feed {FeedId}", alias, runContext.Feed.Id);
                warnings.Add($"Resolver '{alias}' preload failed: {ex.Message}");
            }
        }
    }

    private async Task<decimal> ResolveProductTaxRateAsync(
        PreparedRun run,
        Guid taxGroupId,
        bool pricesIncludeTax,
        CancellationToken cancellationToken)
    {
        var needsProportionalShippingTax = run.Options.IncludeShippingRates &&
                                           (run.IncludeTaxInShipping || (run.ShippingPricesIncludeTax && !run.EnableCrossBorderDynamicVat)) &&
                                           run.ShippingTaxConfig.Mode == ShippingTaxMode.Proportional;
        var needsDestinationBackOut = pricesIncludeTax && !run.EnableCrossBorderDynamicVat && !run.TaxInclusive;
        if (!run.TaxInclusive && !needsProportionalShippingTax && !needsDestinationBackOut)
        {
            return 0m;
        }

        if (run.TaxRatesByGroup.TryGetValue(taxGroupId, out var cachedRate))
        {
            return cachedRate;
        }

        var rate = await taxService.GetApplicableRateAsync(taxGroupId, run.Feed.CountryCode, null, cancellationToken);
        run.TaxRatesByGroup[taxGroupId] = rate;
        return rate;
    }

    private async Task<decimal> ResolveHomeProductTaxRateAsync(
        PreparedRun run,
        Guid taxGroupId,
        bool pricesIncludeTax,
        CancellationToken cancellationToken)
    {
        if (!run.EnableCrossBorderDynamicVat)
        {
            return 0m;
        }

        var needsHomeProportionalShipping = run.Options.IncludeShippingRates &&
                                            run.ShippingPricesIncludeTax &&
                                            run.HomeShippingTaxConfig.Mode == ShippingTaxMode.Proportional;
        if (!pricesIncludeTax && !needsHomeProportionalShipping)
        {
            return 0m;
        }

        if (string.Equals(run.HomeTaxCountryCode, run.Feed.CountryCode, StringComparison.OrdinalIgnoreCase) &&
            run.TaxRatesByGroup.TryGetValue(taxGroupId, out var sameCountryRate))
        {
            return sameCountryRate;
        }

        if (run.HomeTaxRatesByGroup.TryGetValue(taxGroupId, out var cachedHomeRate))
        {
            return cachedHomeRate;
        }

        var rate = await taxService.GetApplicableRateAsync(taxGroupId, run.HomeTaxCountryCode, null, cancellationToken);
        run.HomeTaxRatesByGroup[taxGroupId] = rate;
        return rate;
    }

    private static decimal NormalizeCatalogAmountToNet(
        decimal catalogAmount,
        bool catalogIncludesTax,
        decimal homeTaxRatePercent)
    {
        if (!catalogIncludesTax || homeTaxRatePercent <= 0m)
        {
            return catalogAmount;
        }

        return catalogAmount / (1m + (homeTaxRatePercent / 100m));
    }

    // Checkout rounds the price in the shopper's currency, then the net price, and only then works out the tax. The feed
    // rounds at the same steps, or its price is a cent or a yen away from the one the shopper pays.
    private (string Formatted, decimal Converted) FormatCatalogPrice(
        PreparedRun run,
        FeedPrice price,
        decimal catalogAmount,
        decimal homeTaxRatePercent,
        decimal feedTaxRatePercent)
    {
        var feedAmount = currencyService.Round(catalogAmount * price.GetConversionRate(run), run.FeedCurrency);
        if (price.PricesIncludeTax)
        {
            if (!run.EnableCrossBorderDynamicVat)
            {
                // Matches TaxCalculationService: when cross-border dynamic VAT is disabled, non-home
                // destinations pay the fixed catalog gross price (never stripping home VAT).
                // A tax-exclusive feed backs out only the destination tax rate embedded at checkout
                // (0% when no tax is collected for the feed country).
                return FormatPrice(
                    run.TaxInclusive ? feedAmount : NormalizeCatalogAmountToNet(feedAmount, catalogIncludesTax: true, feedTaxRatePercent),
                    0m,
                    taxInclusive: false,
                    conversionRate: 1m,
                    run.FeedCurrency);
            }

            // Cross-border dynamic VAT enabled: preserve exact catalog gross for same-country tax-inclusive feeds.
            if (run.TaxInclusive &&
                string.Equals(run.HomeTaxCountryCode, run.Feed.CountryCode, StringComparison.OrdinalIgnoreCase))
            {
                return FormatPrice(feedAmount, 0m, taxInclusive: false, conversionRate: 1m, run.FeedCurrency);
            }
        }

        // Net and tax are rounded separately, as TaxCalculationService does
        var netAmount = NormalizeCatalogAmountToNet(feedAmount, price.PricesIncludeTax, homeTaxRatePercent);
        var taxAmount = run.TaxInclusive
            ? currencyService.Round(netAmount * (feedTaxRatePercent / 100m), run.FeedCurrency)
            : 0m;
        return FormatPrice(
            currencyService.Round(netAmount, run.FeedCurrency) + taxAmount,
            0m,
            taxInclusive: false,
            conversionRate: 1m,
            run.FeedCurrency);
    }

    private (string Formatted, decimal Converted) FormatShippingPrice(
        PreparedRun run,
        decimal shippingBaseCost,
        string targetCountryCode,
        decimal homeShippingTaxRate,
        decimal targetShippingTaxRate)
    {
        if (run.ShippingPricesIncludeTax)
        {
            if (!run.EnableCrossBorderDynamicVat)
            {
                if (run.IncludeTaxInShipping)
                {
                    return FormatPrice(shippingBaseCost, 0m, taxInclusive: false, run.ConversionRate, run.FeedCurrency);
                }

                var destinationNetShipping = NormalizeCatalogAmountToNet(shippingBaseCost, catalogIncludesTax: true, targetShippingTaxRate);
                return FormatPrice(destinationNetShipping, 0m, taxInclusive: false, run.ConversionRate, run.FeedCurrency);
            }

            if (run.IncludeTaxInShipping &&
                string.Equals(run.HomeTaxCountryCode, targetCountryCode, StringComparison.OrdinalIgnoreCase))
            {
                return FormatPrice(shippingBaseCost, 0m, taxInclusive: false, run.ConversionRate, run.FeedCurrency);
            }
        }

        var netShipping = NormalizeCatalogAmountToNet(shippingBaseCost, run.ShippingPricesIncludeTax, homeShippingTaxRate);
        return FormatPrice(netShipping, targetShippingTaxRate, run.IncludeTaxInShipping, run.ConversionRate, run.FeedCurrency);
    }

    private (string Formatted, decimal Converted) FormatPrice(
        decimal baseAmount,
        decimal taxRatePercent,
        bool taxInclusive,
        decimal conversionRate,
        string feedCurrency)
    {
        var amount = taxInclusive && taxRatePercent > 0m
            ? baseAmount + (baseAmount * (taxRatePercent / 100m))
            : baseAmount;

        var converted = currencyService.Round(amount * conversionRate, feedCurrency);
        var decimalPlaces = currencyService.GetDecimalPlaces(feedCurrency);
        return ($"{converted.ToString($"F{decimalPlaces}", CultureInfo.InvariantCulture)} {feedCurrency}", converted);
    }

    private (string? ShippingLabel, List<ProductFeedResolvedShippingRate> ShippingRates) ResolveShippingDetails(
        PreparedRun run,
        Product product,
        decimal? totalWeightKg,
        decimal effectiveCatalogPrice,
        bool pricesIncludeTax,
        decimal productTaxRate,
        decimal homeProductTaxRate)
    {
        if (product.ProductRoot.IsDigitalProduct)
        {
            return (null, []);
        }

        var rootWarehouses = product.ProductRoot.ProductRootWarehouses
            .OrderBy(x => x.PriorityOrder)
            .Select(x => x.Warehouse)
            .Where(x => x != null && (run.AllowedWarehouseIds == null || run.AllowedWarehouseIds.Contains(x.Id)))
            .Cast<Warehouse>()
            .ToList();

        var countryCode = run.Feed.CountryCode.Trim().ToUpperInvariant();
        var allowedIds = product.ShippingRestrictionMode == ShippingRestrictionMode.AllowList
            ? product.AllowedShippingOptions.Select(o => o.Id).ToHashSet()
            : null;
        var excludedIds = product.ShippingRestrictionMode == ShippingRestrictionMode.ExcludeList
            ? product.ExcludedShippingOptions.Select(o => o.Id).ToHashSet()
            : null;

        string? shippingLabel = null;
        List<ProductFeedResolvedShippingRate> shippingRates = [];

        foreach (var warehouse in rootWarehouses)
        {
            if (!warehouse.CanServeCountry(countryCode))
            {
                continue;
            }

            IEnumerable<ShippingOption> candidateOptions = warehouse.ShippingOptions
                .Where(s => s.IsEnabled);

            if (allowedIds != null)
            {
                candidateOptions = candidateOptions.Where(s => allowedIds.Contains(s.Id));
            }
            else if (excludedIds != null)
            {
                candidateOptions = candidateOptions.Where(s => !excludedIds.Contains(s.Id));
            }

            if (!product.ProductRoot.AllowExternalCarrierShipping)
            {
                candidateOptions = candidateOptions
                    .Where(s => !run.UsesLiveRatesLookup.GetValueOrDefault(s.ProviderKey, false));
            }

            var eligible = shippingOptionEligibilityService.GetEligibleOptions(
                    candidateOptions,
                    countryCode,
                    null,
                    run.EnabledProviderKeys,
                    run.UsesLiveRatesLookup)
                .Select(x => x.Option)
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Id)
                .ToList();

            if (eligible.Count == 0)
            {
                continue;
            }

            shippingLabel ??= FirstNonEmpty(
                eligible[0].Name,
                eligible[0].ServiceType,
                run.ProviderDisplayNames.GetValueOrDefault(eligible[0].ProviderKey));

            if (run.Options.IncludeShippingRates)
            {
                var resolveTargetShippingTax = run.IncludeTaxInShipping || (run.ShippingPricesIncludeTax && !run.EnableCrossBorderDynamicVat);
                var shippingTaxRate = ResolveEffectiveShippingTaxRate(run.ShippingTaxConfig, resolveTargetShippingTax, productTaxRate);
                var homeShippingTaxRate = ResolveEffectiveShippingTaxRate(run.HomeShippingTaxConfig, run.ShippingPricesIncludeTax && run.EnableCrossBorderDynamicVat, homeProductTaxRate);
                foreach (var option in eligible)
                {
                    if (run.UsesLiveRatesLookup.GetValueOrDefault(option.ProviderKey, false))
                    {
                        continue;
                    }

                    var hasOrderTiers = option.PriceTiers.Count > 0 || option.QuantityTiers.Count > 0;
                    decimal? baseCost;
                    if (hasOrderTiers)
                    {
                        var netSubTotal = pricesIncludeTax
                            ? currencyService.Round(
                                NormalizeCatalogAmountToNet(
                                    effectiveCatalogPrice,
                                    catalogIncludesTax: true,
                                    run.EnableCrossBorderDynamicVat ? homeProductTaxRate : productTaxRate),
                                run.StoreCurrency)
                            : effectiveCatalogPrice;
                        var itemTax = pricesIncludeTax
                            ? Math.Max(0m, effectiveCatalogPrice - netSubTotal)
                            : (productTaxRate > 0m ? currencyService.Round(netSubTotal * (productTaxRate / 100m), run.StoreCurrency) : 0m);

                        baseCost = _shippingCostResolver.GetTotalShippingCost(new Shipping.Services.Parameters.ShippingCostCalculationParameters
                        {
                            ShippingOption = option,
                            CountryCode = countryCode,
                            RegionCode = null,
                            WeightKg = totalWeightKg,
                            OrderSubTotal = netSubTotal,
                            OrderTax = itemTax,
                            ItemQuantity = 1,
                            CurrencyCode = run.StoreCurrency
                        });
                    }
                    else
                    {
                        baseCost = _shippingCostResolver.GetTotalShippingCost(
                            option,
                            countryCode,
                            regionCode: null,
                            weightKg: totalWeightKg);
                    }

                    if (!baseCost.HasValue)
                    {
                        continue;
                    }

                    var (costFormatted, costConverted) = FormatShippingPrice(
                        run,
                        baseCost.Value,
                        countryCode,
                        homeShippingTaxRate,
                        shippingTaxRate);

                    shippingRates.Add(new ProductFeedResolvedShippingRate
                    {
                        CountryCode = countryCode,
                        ServiceName = FirstNonEmpty(option.Name, option.ServiceType, "Standard")!,
                        CostConverted = costConverted,
                        CostFormatted = costFormatted,
                        MinTransitDays = option.IsNextDay ? 1 : (option.DaysFrom > 0 ? option.DaysFrom : null),
                        MaxTransitDays = option.IsNextDay ? 1 : (option.DaysTo > 0 ? option.DaysTo : null)
                    });
                }
            }

            // Use the highest-priority eligible warehouse serving this country
            break;
        }

        // Sort deterministically and deduplicate identical (CountryCode, ServiceName) entries (keeping cheapest/fastest)
        // so feeds never emit conflicting duplicate <g:shipping> service elements when same-named options overlap.
        shippingRates = shippingRates
            .OrderBy(r => r.CostConverted)
            .ThenBy(r => r.MinTransitDays ?? int.MaxValue)
            .ThenBy(r => r.MaxTransitDays ?? int.MaxValue)
            .ThenBy(r => r.ServiceName, StringComparer.OrdinalIgnoreCase)
            .GroupBy(r => (r.CountryCode.ToUpperInvariant(), r.ServiceName.ToUpperInvariant()))
            .Select(g => g.First())
            .ToList();

        return (shippingLabel, shippingRates);
    }

    private static decimal ResolveEffectiveShippingTaxRate(
        ShippingTaxConfigurationResult shippingTaxConfig,
        bool includeTaxInShipping,
        decimal productTaxRate)
    {
        if (!includeTaxInShipping)
        {
            return 0m;
        }

        return shippingTaxConfig.Mode switch
        {
            ShippingTaxMode.NotTaxed => 0m,
            ShippingTaxMode.FixedRate => shippingTaxConfig.Rate ?? 0m,
            ShippingTaxMode.Proportional => productTaxRate,
            ShippingTaxMode.ProviderCalculated => 0m,
            _ => 0m
        };
    }

    private static async Task<Dictionary<Guid, Dictionary<Guid, (int AvailableStock, bool IsTracked, bool CanBackorder)>>> LoadExplodedBundleStockAsync(
        MerchelloDbContext db,
        HashSet<Guid>? allowedProductRootIds,
        Guid? restrictedCatalogStoreId,
        HashSet<Guid>? allowedWarehouseIds,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, Dictionary<Guid, (int AvailableStock, bool IsTracked, bool CanBackorder)>>();
        if (allowedProductRootIds is { Count: 0 })
        {
            return result;
        }

        var bundleQuery = db.Products
            .AsNoTracking()
            .Where(p => p.IsBundle &&
                        p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents &&
                        !p.RemoveFromFeed);

        if (restrictedCatalogStoreId.HasValue && restrictedCatalogStoreId.Value != Guid.Empty)
        {
            var storeId = restrictedCatalogStoreId.Value;
            bundleQuery = bundleQuery.Where(p =>
                db.MerchelloStoreProducts.Any(sp => sp.StoreId == storeId && sp.ProductRootId == p.ProductRootId));
        }
        else if (allowedProductRootIds != null)
        {
            var allowedList = allowedProductRootIds.ToList();
            bundleQuery = bundleQuery.Where(p => allowedList.Contains(p.ProductRootId));
        }

        var bundles = await bundleQuery
            .Select(p => new { p.Id, p.ProductRootId })
            .ToListAsync(cancellationToken);

        if (bundles.Count == 0)
        {
            return result;
        }

        var allComponents = await db.ProductBundleComponents
            .AsNoTracking()
            .Include(c => c.ComponentProduct!)
                .ThenInclude(p => p.ProductRoot)
            .Where(c => !c.IsOptional && c.Quantity > 0)
            .OrderBy(c => c.SortOrder)
            .ToListAsync(cancellationToken);

        var componentsByBundle = allComponents
            .GroupBy(c => c.BundleProductId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var bundleRootIds = bundles.Select(b => b.ProductRootId).Distinct().ToList();
        var rootWarehouses = await db.ProductRootWarehouses
            .AsNoTracking()
            .Where(prw => bundleRootIds.Contains(prw.ProductRootId))
            .Select(prw => new { prw.ProductRootId, prw.WarehouseId })
            .ToListAsync(cancellationToken);

        var warehousesByRoot = rootWarehouses
            .GroupBy(x => x.ProductRootId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.WarehouseId).Distinct().ToList());

        var leafByBundle = new Dictionary<Guid, Dictionary<Guid, int>>(bundles.Count);
        var allLeafProductIds = new HashSet<Guid>();
        var digitalParts = allComponents
            .Where(c => c.ComponentProduct?.ProductRoot?.IsDigitalProduct == true)
            .Select(c => c.ComponentProductId)
            .ToHashSet();

        foreach (var bundle in bundles)
        {
            var leaves = BundlePhysicalParts.Of(bundle.Id, ExpandBundleLeavesInMemory(bundle.Id, componentsByBundle), digitalParts);
            leafByBundle[bundle.Id] = leaves;
            foreach (var leafId in leaves.Keys)
            {
                allLeafProductIds.Add(leafId);
            }
        }

        var componentStockLookup = new Dictionary<(Guid ProductId, Guid WarehouseId), (int Stock, int Reserved, bool TrackStock, int BackorderLimit)>();
        if (allLeafProductIds.Count > 0)
        {
            foreach (var chunk in allLeafProductIds.Chunk(500))
            {
                var chunkIds = chunk.ToList();
                var rows = await db.ProductWarehouses
                    .AsNoTracking()
                    .Where(pw => chunkIds.Contains(pw.ProductId))
                    .Select(pw => new { pw.ProductId, pw.WarehouseId, pw.Stock, pw.ReservedStock, pw.TrackStock, pw.AllowBackorder, pw.BackorderLimit })
                    .ToListAsync(cancellationToken);
                foreach (var row in rows)
                {
                    componentStockLookup[(row.ProductId, row.WarehouseId)] =
                        (row.Stock, row.ReservedStock, row.TrackStock, row.AllowBackorder ? row.BackorderLimit ?? int.MaxValue : 0);
                }
            }
        }

        foreach (var bundle in bundles)
        {
            var leaves = leafByBundle[bundle.Id];

            // Checkout sells the bundle only from the warehouses that are linked to it.
            var whIds = warehousesByRoot.GetValueOrDefault(bundle.ProductRootId) ?? [];

            if (allowedWarehouseIds != null)
            {
                whIds = whIds.Where(allowedWarehouseIds.Contains).ToList();
            }

            var perWarehouse = new Dictionary<Guid, (int AvailableStock, bool IsTracked, bool CanBackorder)>();
            foreach (var warehouseId in whIds)
            {
                if (leaves.Count == 0)
                {
                    perWarehouse[warehouseId] = (0, true, false);
                    continue;
                }

                var floorMin = int.MaxValue;
                var anyTracked = false;
                var missingComponent = false;
                var canBackorder = true;

                foreach (var (compId, requiredPerBundle) in leaves)
                {
                    if (!componentStockLookup.TryGetValue((compId, warehouseId), out var pw))
                    {
                        missingComponent = true;
                        break;
                    }

                    if (!pw.TrackStock)
                    {
                        continue;
                    }

                    anyTracked = true;
                    var compAvail = Math.Max(0, pw.Stock - pw.Reserved);
                    var kitsPossible = compAvail / Math.Max(1, requiredPerBundle);
                    if (kitsPossible < floorMin)
                    {
                        floorMin = kitsPossible;
                    }

                    canBackorder &= (long)pw.Stock + pw.BackorderLimit - pw.Reserved >= requiredPerBundle;
                }

                if (missingComponent)
                {
                    perWarehouse[warehouseId] = (0, true, false);
                }
                else if (!anyTracked)
                {
                    perWarehouse[warehouseId] = (int.MaxValue, false, false);
                }
                else
                {
                    perWarehouse[warehouseId] = (floorMin == int.MaxValue ? 0 : floorMin, true, canBackorder);
                }
            }

            result[bundle.Id] = perWarehouse;
        }

        return result;
    }

    private static Dictionary<Guid, int> ExpandBundleLeavesInMemory(
        Guid bundleProductId,
        Dictionary<Guid, List<ProductBundleComponent>> componentsByBundle)
    {
        var memo = new Dictionary<Guid, Dictionary<Guid, long>>();
        var visiting = new HashSet<Guid>();
        var raw = ExpandBundleLeavesMemoized(bundleProductId, componentsByBundle, memo, visiting, depth: 0);
        var leafTotals = new Dictionary<Guid, int>(raw.Count);
        foreach (var (compId, qty) in raw)
        {
            leafTotals[compId] = qty > int.MaxValue ? int.MaxValue : (int)qty;
        }

        return leafTotals;
    }

    private static Dictionary<Guid, long> ExpandBundleLeavesMemoized(
        Guid currentId,
        Dictionary<Guid, List<ProductBundleComponent>> componentsByBundle,
        Dictionary<Guid, Dictionary<Guid, long>> memo,
        HashSet<Guid> visiting,
        int depth)
    {
        if (memo.TryGetValue(currentId, out var cached))
        {
            return cached;
        }

        var result = new Dictionary<Guid, long>();
        if (depth >= 16 || !visiting.Add(currentId))
        {
            return result;
        }

        try
        {
            if (!componentsByBundle.TryGetValue(currentId, out var comps))
            {
                return result;
            }

            foreach (var comp in comps)
            {
                long edgeQty = Math.Max(1, comp.Quantity);
                if (comp.ComponentProduct is { IsBundle: true, BundleFulfilmentMode: BundleFulfilmentMode.ExplodeComponents } &&
                    !visiting.Contains(comp.ComponentProductId))
                {
                    var childLeaves = ExpandBundleLeavesMemoized(comp.ComponentProductId, componentsByBundle, memo, visiting, depth + 1);
                    foreach (var (leafId, leafQty) in childLeaves)
                    {
                        var scaled = MultiplySaturating(edgeQty, leafQty);
                        result[leafId] = AddSaturating(result.GetValueOrDefault(leafId), scaled);
                    }
                }
                else
                {
                    result[comp.ComponentProductId] = AddSaturating(result.GetValueOrDefault(comp.ComponentProductId), edgeQty);
                }
            }
        }
        finally
        {
            visiting.Remove(currentId);
        }

        memo[currentId] = result;
        return result;
    }

    private static long MultiplySaturating(long a, long b)
    {
        if (a <= 0 || b <= 0) return 0;
        return a > int.MaxValue / b ? int.MaxValue : a * b;
    }

    private static long AddSaturating(long a, long b)
    {
        var sum = a + b;
        return sum > int.MaxValue || sum < 0 ? int.MaxValue : sum;
    }

    private async Task<string?> ResolveConfiguredValueAsync(
        string sourceType,
        string? staticValue,
        string? resolverAlias,
        IReadOnlyDictionary<string, string> args,
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, IProductFeedValueResolver> resolversByAlias,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        if (string.Equals(sourceType, "resolver", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(resolverAlias))
            {
                warnings.Add("Resolver source selected but resolver alias was missing.");
                return null;
            }

            if (!resolversByAlias.TryGetValue(resolverAlias.Trim(), out var resolver))
            {
                warnings.Add($"Resolver '{resolverAlias}' was not found.");
                return null;
            }

            try
            {
                return await resolver.ResolveAsync(context, args, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Product feed resolver '{ResolverAlias}' failed for product {ProductId}",
                    resolverAlias,
                    context.Product.Id);
                warnings.Add($"Resolver '{resolverAlias}' failed for product {context.Product.Id}: {ex.Message}");
                return null;
            }
        }

        return staticValue;
    }

    private static string ResolveItemId(Product product, string? productIdSource)
    {
        if (string.Equals(productIdSource, "sku", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(product.Sku))
        {
            return product.Sku.Trim();
        }

        return product.Id.ToString();
    }

    private static string? ResolveMpn(Product product, string? mpnSource)
    {
        var normalized = mpnSource?.Trim().ToLowerInvariant() ?? "suppliersku";
        return normalized switch
        {
            "none" => null,
            "sku" => FirstNonEmpty(product.Sku),
            "supplierskuorsku" => FirstNonEmpty(product.SupplierSku, product.Sku),
            _ => FirstNonEmpty(product.SupplierSku)
        };
    }

    private static string? ResolveTitle(Product product, ProductRoot root, ProductFeedOptions options, int maxTitleLength = 150)
    {
        var baseTitle = FirstNonEmpty(product.ShoppingFeedTitle);
        if (string.IsNullOrWhiteSpace(baseTitle))
        {
            var rootName = FirstNonEmpty(root.RootName);
            var productName = FirstNonEmpty(product.Name);
            var titleFormat = options.TitleFormat?.Trim().ToLowerInvariant() ?? "rootandvariant";

            baseTitle = titleFormat switch
            {
                "rootonly" => FirstNonEmpty(rootName, productName),
                "variantonly" => FirstNonEmpty(productName, rootName),
                _ => !string.IsNullOrWhiteSpace(rootName) && !string.IsNullOrWhiteSpace(productName)
                    ? string.Equals(rootName, productName, StringComparison.OrdinalIgnoreCase)
                        ? rootName
                        : $"{rootName} - {productName}"
                    : FirstNonEmpty(productName, rootName)
            };
        }

        if (string.IsNullOrWhiteSpace(baseTitle))
        {
            return null;
        }

        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(options.TitlePrefix)) parts.Add(options.TitlePrefix.Trim());
        parts.Add(baseTitle);
        if (!string.IsNullOrWhiteSpace(options.TitleSuffix)) parts.Add(options.TitleSuffix.Trim());

        var combined = string.Join(" ", parts);
        return options.TruncateLongFields ? ProductFeedValueHelpers.TruncateText(combined, Math.Max(1, maxTitleLength)) : combined;
    }

    private static string? ResolveDescription(
        Product product,
        ProductRoot root,
        ProductFeedOptions options,
        bool forcePlainText,
        int maxDescriptionLength = 5000)
    {
        var raw = FirstNonEmpty(
            ProductFeedValueHelpers.ExtractTipTapMarkup(product.ShoppingFeedDescription),
            ProductFeedValueHelpers.ExtractTipTapMarkup(root.Description),
            ProductFeedValueHelpers.ExtractTipTapMarkup(root.MetaDescription),
            root.RootName);

        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var result = forcePlainText || options.StripHtmlFromDescription
            ? ProductFeedValueHelpers.StripHtmlToPlainText(raw) ?? raw
            : raw;

        return options.TruncateLongFields ? ProductFeedValueHelpers.TruncateText(result, Math.Max(1, maxDescriptionLength)) : result;
    }

    private static string? ResolveBrand(Product product, ProductRoot root, string storeName, ProductFeedOptions options)
    {
        var configuredBrand = FirstNonEmpty(product.ShoppingFeedBrand, root.ShoppingFeedBrand);
        if (!string.IsNullOrWhiteSpace(configuredBrand))
        {
            return configuredBrand;
        }

        var supplier = ProductFeedValueHelpers.ResolveSupplierName(root);
        if (!string.IsNullOrWhiteSpace(supplier))
        {
            return supplier;
        }

        if (!string.IsNullOrWhiteSpace(options.DefaultBrand))
        {
            return options.DefaultBrand.Trim();
        }

        return options.FallbackBrandToStoreName ? storeName : null;
    }

    private static string? ResolveProductTypePath(ProductRoot root)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(root.ProductType?.Name))
        {
            parts.Add(root.ProductType.Name.Trim());
        }

        var primaryCollection = root.Collections
            .Select(c => c.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(primaryCollection) &&
            !parts.Any(p => string.Equals(p, primaryCollection.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            parts.Add(primaryCollection.Trim());
        }

        return parts.Count > 0 ? string.Join(" > ", parts) : null;
    }

    private (string? ImageLink, List<string> AdditionalImageLinks) ResolveImageLinks(
        string baseUrl,
        Product product,
        ProductRoot root,
        Dictionary<string, string?> mediaUrlCache,
        int maxAdditionalImages)
    {
        var imageReferences = new List<string>();
        AddImageReferences(imageReferences, product.Images);

        if (!product.ExcludeRootProductImages)
        {
            AddImageReferences(imageReferences, root.RootImages);
        }

        if (imageReferences.Count == 0)
        {
            return (null, []);
        }

        var resolvedLinks = new List<string>(imageReferences.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var imageReference in imageReferences)
        {
            var resolved = ResolveImageReference(baseUrl, imageReference, mediaUrlCache);
            if (string.IsNullOrWhiteSpace(resolved))
            {
                continue;
            }

            if (seen.Add(resolved))
            {
                resolvedLinks.Add(resolved);
            }
        }

        if (resolvedLinks.Count == 0)
        {
            return (null, []);
        }

        var mainImageLink = resolvedLinks[0];
        var additionalImageLinks = maxAdditionalImages > 0
            ? resolvedLinks.Skip(1).Take(maxAdditionalImages).ToList()
            : [];

        return (mainImageLink, additionalImageLinks);
    }

    private string? ResolveImageReference(
        string baseUrl,
        string imageReference,
        Dictionary<string, string?> mediaUrlCache)
    {
        if (!mediaUrlCache.TryGetValue(imageReference, out var resolved))
        {
            resolved = mediaUrlResolver.ResolveMediaUrl(imageReference);
            if (string.IsNullOrWhiteSpace(resolved))
            {
                if (imageReference.StartsWith("/", StringComparison.Ordinal) ||
                    imageReference.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    imageReference.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    resolved = imageReference;
                }
            }

            mediaUrlCache[imageReference] = resolved;
        }

        if (string.IsNullOrWhiteSpace(resolved))
        {
            return null;
        }

        return ToAbsoluteImageUrl(baseUrl, resolved);
    }

    private static void CollectUncachedImageRefs(
        IEnumerable<string> source,
        Dictionary<string, string?> cache,
        List<string> destination)
    {
        foreach (var imageReference in source)
        {
            if (string.IsNullOrWhiteSpace(imageReference))
            {
                continue;
            }

            var trimmed = imageReference.Trim();
            if (!cache.ContainsKey(trimmed))
            {
                destination.Add(trimmed);
            }
        }
    }

    private static void AddImageReferences(List<string> destination, IEnumerable<string> source)
    {
        foreach (var imageReference in source)
        {
            if (!string.IsNullOrWhiteSpace(imageReference))
            {
                destination.Add(imageReference.Trim());
            }
        }
    }

    private async Task<(MerchelloSettings Merchello, MerchelloStorePoliciesSettings Policies)> ResolveEffectiveSettingsAsync(
        CancellationToken cancellationToken)
    {
        if (storeSettingsService == null)
        {
            return (settings.Value, new MerchelloStorePoliciesSettings());
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        return (runtime.Merchello, runtime.Policies ?? new MerchelloStorePoliciesSettings());
    }

    private string ResolveBaseUrl(StoreSettings effectiveStore)
    {
        if (TryNormalizeHttpUrl(effectiveStore.WebsiteUrl, out var configuredStoreUrl))
        {
            return configuredStoreUrl;
        }

        if (TryNormalizeHttpUrl(settings.Value.Store?.WebsiteUrl, out var appSettingsUrl))
        {
            return appSettingsUrl;
        }

        // Never persist an unvalidated public Host header into shared feed artifacts or DB snapshots (S09-09).
        var request = httpContextAccessor.HttpContext?.Request;
        if (request != null && request.Host.HasValue && IsTrustedLocalHost(request.Host.Host))
        {
            return $"{request.Scheme}://{request.Host}{request.PathBase}".TrimEnd('/');
        }

        logger.LogWarning(
            "Store WebsiteUrl is not configured for product feed generation; refusing to persist untrusted request Host header into shared feed artifacts. Configure Store Settings > Website URL.");
        return "https://localhost";
    }

    private static bool IsTrustedLocalHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) &&
        (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(host, "127.0.0.1", StringComparison.Ordinal) ||
         string.Equals(host, "::1", StringComparison.Ordinal) ||
         string.Equals(host, "[::1]", StringComparison.Ordinal));

    private string ResolveStoreName(StoreSettings effectiveStore) =>
        FirstNonEmpty(effectiveStore.Name, settings.Value.Store?.Name, "Merchello")!;

    private static bool TryNormalizeHttpUrl(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            normalized = uri.ToString().TrimEnd('/');
            return true;
        }

        return false;
    }

    private static string? BuildProductLink(string baseUrl, string? rootUrl, string? variantUrl)
    {
        if (Uri.TryCreate(variantUrl, UriKind.Absolute, out var absoluteVariant) &&
            (absoluteVariant.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             absoluteVariant.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return absoluteVariant.ToString();
        }

        var normalizedRoot = NormalizePath(rootUrl);
        var normalizedVariant = NormalizePath(variantUrl);

        string? combinedPath;
        if (string.IsNullOrWhiteSpace(normalizedVariant))
        {
            combinedPath = normalizedRoot;
        }
        else if (string.IsNullOrWhiteSpace(normalizedRoot) ||
                 string.Equals(normalizedVariant, normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                 normalizedVariant.StartsWith($"{normalizedRoot}/", StringComparison.OrdinalIgnoreCase))
        {
            combinedPath = normalizedVariant;
        }
        else
        {
            combinedPath = $"{normalizedRoot}/{normalizedVariant}";
        }

        return ToAbsoluteUrl(baseUrl, combinedPath);
    }

    private static string NormalizeCondition(string? value, Guid productId, List<string> warnings)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(normalized) && AllowedConditions.Contains(normalized))
        {
            return normalized;
        }

        if (!string.IsNullOrWhiteSpace(value))
        {
            warnings.Add($"Product {productId} had unsupported condition '{value}'. Defaulted to 'new'.");
        }

        return "new";
    }

    private static string? NormalizePath(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().Trim('/');

    public static string? ToAbsoluteUrl(string baseUrl, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return StoreUrlHelper.TryBuildStorefrontUrl(baseUrl, value);
    }

    public static string? ToAbsoluteImageUrl(string baseUrl, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        // Umbraco media paths (/media/...) are served at the host origin root, not under store path prefixes like /eu.
        return value.TrimStart().StartsWith("/media/", StringComparison.OrdinalIgnoreCase)
            ? StoreUrlHelper.TryBuildOriginRootUrl(baseUrl, value)
            : ToAbsoluteUrl(baseUrl, value);
    }

    public static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    public static T Deserialize<T>(string? json, T fallback)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return fallback;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions) ?? fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }
}
