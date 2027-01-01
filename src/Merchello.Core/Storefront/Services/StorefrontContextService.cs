using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Localization.Services;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Helpers;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Services;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Storefront.Services;

public class StorefrontContextService(
    IHttpContextAccessor httpContextAccessor,
    IOptions<MerchelloSettings> settings,
    ILocationsService locationsService,
    ILocalityCatalog localityCatalog,
    ICurrencyService currencyService,
    ICountryCurrencyMappingService countryCurrencyMapping,
    IExchangeRateCache exchangeRateCache,
    ICheckoutService checkoutService,
    IProductService productService,
    ITaxProviderManager taxProviderManager,
    IShippingOptionEligibilityService shippingOptionEligibilityService,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IShippingProviderManager? shippingProviderManager = null,
    IProductBundleService? productBundleService = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IStoreContext? storeContext = null,
    IMarketService? marketService = null,
    ICheckoutLocalizationService? checkoutLocalizationService = null,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null) : IStorefrontContextService
{
    private const int CookieExpiryDays = 30;
    private const string ShippingLocationCacheKeyPrefix = "merchello:ShippingLocation";
    private const string DisplayContextCacheKeyPrefix = "merchello:DisplayContext";
    private const string BasketCacheKey = "merchello:Basket";
    private const string CurrencyOverrideKeyPrefix = "merchello:CurrencyOverride";
    private const string RequestOnlyKeyPrefix = "merchello:RequestOnlyContext";

    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;
    private readonly IShippingProviderManager? _shippingProviderManager = shippingProviderManager;

    private string ScopeKey(string prefix)
    {
        var storeId = storeContext?.CurrentStoreId ?? Guid.Empty;
        return storeId == Guid.Empty ? prefix : $"{prefix}:{storeId:N}";
    }

    private string ShippingCountryCookieName => StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.ShippingCountry, storeContext);
    private string ShippingRegionCookieName => StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.ShippingRegion, storeContext);
    private string CurrencyCookieName => StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.Currency, storeContext);

    public async Task<ShippingLocation> GetShippingLocationAsync(CancellationToken ct = default)
    {
        var httpContext = httpContextAccessor.HttpContext;
        var shippingLocationCacheKey = ScopeKey(ShippingLocationCacheKeyPrefix);

        // Cache per-request to avoid repeated DB lookups within the same HTTP request
        if (httpContext?.Items.TryGetValue(shippingLocationCacheKey, out var cached) == true && cached is ShippingLocation cachedLocation)
            return cachedLocation;

        var (countryCode, regionCode) = ShopperCountry.Read(httpContext, storeContext);

        // Validate country code against available countries
        var availableCountries = await locationsService.GetAvailableCountriesAsync(
            new GetAvailableCountriesParameters(),
            ct);
        var availableCountryCodes = availableCountries.Select(c => c.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // If cookie country is invalid (e.g. removed from warehouse service regions), reset region and try settings default
        var countryWasReplaced = false;
        if (string.IsNullOrWhiteSpace(countryCode) || !availableCountryCodes.Contains(countryCode))
        {
            var effectiveSettings = await GetEffectiveSettingsAsync(ct);
            countryCode = effectiveSettings.DefaultShippingCountry;
            regionCode = null;
            countryWasReplaced = true;
        }

        // If settings default is invalid, use fallback
        if (string.IsNullOrWhiteSpace(countryCode) || !availableCountryCodes.Contains(countryCode))
        {
            countryCode = availableCountryCodes.Contains(Constants.FallbackCountryCode)
                ? Constants.FallbackCountryCode
                : availableCountries.FirstOrDefault()?.Code ?? Constants.FallbackCountryCode;
            regionCode = null;
            countryWasReplaced = true;
        }

        // Get country name
        var countries = await localityCatalog.GetCountriesAsync(ct);
        var country = countries.FirstOrDefault(c => c.Code.Equals(countryCode, StringComparison.OrdinalIgnoreCase));
        var countryName = country?.Name ?? countryCode;

        // Validate region against serviceable regions (not just ISO catalog) so excluded regions cannot persist
        string? regionName = null;
        var regionWasReplaced = false;
        if (!string.IsNullOrWhiteSpace(regionCode))
        {
            var availableRegions = await locationsService.GetAvailableRegionsAsync(
                new GetAvailableRegionsParameters { CountryCode = countryCode },
                ct);
            if (availableRegions != null)
            {
                var availableRegion = availableRegions.FirstOrDefault(r =>
                    r.RegionCode.Equals(regionCode, StringComparison.OrdinalIgnoreCase));
                if (availableRegion != null)
                {
                    regionName = availableRegion.Name;
                }
                else
                {
                    regionCode = null;
                    regionWasReplaced = true;
                }
            }
            else
            {
                // Fallback when ILocationsService is mocked without GetAvailableRegionsAsync configured
                var regions = await localityCatalog.GetRegionsAsync(countryCode, ct);
                var catalogRegion = regions?.FirstOrDefault(r =>
                    r.RegionCode.Equals(regionCode, StringComparison.OrdinalIgnoreCase));
                if (catalogRegion != null)
                {
                    regionName = catalogRegion.Name;
                }
                else
                {
                    regionCode = null;
                    regionWasReplaced = true;
                }
            }
        }

        var location = new ShippingLocation(countryCode.ToUpperInvariant(), countryName, regionCode?.ToUpperInvariant(), regionName);

        // If the browser sent a stale cookie for a country or region removed from warehouse service regions,
        // clear the stale cookies so subsequent requests stay consistent.
        if ((countryWasReplaced || regionWasReplaced) &&
            httpContext != null &&
            !httpContext.Response.HasStarted &&
            (httpContext.Request.Cookies.ContainsKey(ShippingCountryCookieName) ||
             httpContext.Request.Cookies.ContainsKey(ShippingRegionCookieName)))
        {
            try
            {
                var deleteOptions = StorefrontCookieHelper.BuildDeleteOptions(_settings.Cookies, httpContext, httpOnly: false);
                if (countryWasReplaced)
                {
                    httpContext.Response.Cookies.Delete(ShippingCountryCookieName, deleteOptions);
                }

                httpContext.Response.Cookies.Delete(ShippingRegionCookieName, deleteOptions);
            }
            catch
            {
                // Ignore mock HttpResponse implementations in unit tests.
            }
        }

        httpContext?.Items[shippingLocationCacheKey] = location;
        return location;
    }

    public void SetShippingCountry(string countryCode, string? regionCode = null) =>
        SetShippingCountry(countryCode, regionCode, currencyCodeOverride: null);

    public void SetShippingCountry(string countryCode, string? regionCode, string? currencyCodeOverride)
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext == null) return;

        var shippingLocationCacheKey = ScopeKey(ShippingLocationCacheKeyPrefix);
        var displayContextCacheKey = ScopeKey(DisplayContextCacheKeyPrefix);
        var shippingCountryOverrideKey = ShopperCountry.CountryOverrideKey(storeContext);
        var shippingRegionOverrideKey = ShopperCountry.RegionOverrideKey(storeContext);

        // Invalidate per-request caches since location is changing
        httpContext.Items.Remove(shippingLocationCacheKey);
        httpContext.Items.Remove(displayContextCacheKey);
        httpContext.Items.Remove(BasketCacheKey);

        var normalizedCountryCode = countryCode.ToUpperInvariant();
        var normalizedRegionCode = string.IsNullOrWhiteSpace(regionCode)
            ? null
            : regionCode.ToUpperInvariant();

        // Keep same-request reads consistent with the just-set values.
        httpContext.Items[shippingCountryOverrideKey] = normalizedCountryCode;
        if (normalizedRegionCode != null)
        {
            httpContext.Items[shippingRegionOverrideKey] = normalizedRegionCode;
        }
        else
        {
            httpContext.Items.Remove(shippingRegionOverrideKey);
        }

        if (IsRequestOnly(httpContext))
        {
            return;
        }

        var cookieOptions = StorefrontCookieHelper.BuildAppendOptions(
            _settings.Cookies,
            httpContext,
            expires: DateTimeOffset.UtcNow.AddDays(CookieExpiryDays),
            httpOnly: false); // Allow JS to read for dropdown display

        httpContext.Response.Cookies.Append(ShippingCountryCookieName, normalizedCountryCode, cookieOptions);

        if (normalizedRegionCode != null)
        {
            httpContext.Response.Cookies.Append(ShippingRegionCookieName, normalizedRegionCode, cookieOptions);
        }
        else
        {
            httpContext.Response.Cookies.Delete(
                ShippingRegionCookieName,
                StorefrontCookieHelper.BuildDeleteOptions(
                    _settings.Cookies,
                    httpContext,
                    httpOnly: false));
        }

        // Automatically update currency based on explicit override (e.g. Market.CurrencyCode) or country mapping
        var currencyCode = !string.IsNullOrWhiteSpace(currencyCodeOverride)
            ? currencyCodeOverride
            : countryCurrencyMapping.GetCurrencyForCountry(countryCode);
        SetCurrency(currencyCode);
    }

    public void UseForThisRequest(string currencyCode, string? countryCode, string? regionCode)
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext == null || !IsValidCurrencyCode(currencyCode)) return;

        httpContext.Items[ScopeKey(RequestOnlyKeyPrefix)] = true;
        httpContext.Items[ScopeKey(CurrencyOverrideKeyPrefix)] = currencyCode.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(countryCode))
        {
            httpContext.Items[ShopperCountry.CountryOverrideKey(storeContext)] = countryCode.Trim().ToUpperInvariant();
            httpContext.Items[ShopperCountry.RegionOverrideKey(storeContext)] = string.IsNullOrWhiteSpace(regionCode)
                ? null
                : regionCode.Trim().ToUpperInvariant();
        }

        httpContext.Items.Remove(ScopeKey(ShippingLocationCacheKeyPrefix));
        httpContext.Items.Remove(ScopeKey(DisplayContextCacheKeyPrefix));
    }

    private bool IsRequestOnly(HttpContext httpContext) => httpContext.Items.ContainsKey(ScopeKey(RequestOnlyKeyPrefix));

    public async Task<StorefrontCurrency> ResolveCurrencyForCountryAsync(string countryCode, CancellationToken ct = default)
    {
        var normalizedCountry = countryCode?.Trim().ToUpperInvariant() ?? string.Empty;
        string? candidateCurrency = null;

        if (marketService != null && !string.IsNullOrWhiteSpace(normalizedCountry))
        {
            var activeMarket = await marketService.ResolveMarketForCountryAsync(normalizedCountry, ct);
            if (!string.IsNullOrWhiteSpace(activeMarket?.CurrencyCode))
            {
                candidateCurrency = activeMarket.CurrencyCode.Trim().ToUpperInvariant();
            }
        }

        if (string.IsNullOrWhiteSpace(candidateCurrency) && !string.IsNullOrWhiteSpace(normalizedCountry))
        {
            candidateCurrency = countryCurrencyMapping.GetCurrencyForCountry(normalizedCountry);
        }

        var currencyContext = await ResolveValidatedCurrencyContextAsync(candidateCurrency, ct);
        return new StorefrontCurrency(
            currencyContext.CurrencyCode,
            currencyContext.CurrencySymbol,
            currencyContext.DecimalPlaces);
    }

    public async Task<StorefrontCurrency> GetCurrencyAsync(CancellationToken ct = default)
    {
        var currencyContext = await GetCurrencyContextAsync(ct);
        return new StorefrontCurrency(
            currencyContext.CurrencyCode,
            currencyContext.CurrencySymbol,
            currencyContext.DecimalPlaces);
    }

    public void SetCurrency(string currencyCode)
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext == null || !IsValidCurrencyCode(currencyCode) || IsRequestOnly(httpContext)) return;
        var normalizedCurrencyCode = currencyCode.Trim().ToUpperInvariant();

        // Keep same-request reads consistent and invalidate derived context cache.
        httpContext.Items[ScopeKey(CurrencyOverrideKeyPrefix)] = normalizedCurrencyCode;
        httpContext.Items.Remove(ScopeKey(DisplayContextCacheKeyPrefix));

        var cookieOptions = StorefrontCookieHelper.BuildAppendOptions(
            _settings.Cookies,
            httpContext,
            expires: DateTimeOffset.UtcNow.AddDays(CookieExpiryDays),
            httpOnly: false); // Allow JS to read for display

        httpContext.Response.Cookies.Append(CurrencyCookieName, normalizedCurrencyCode, cookieOptions);
    }

    public async Task<int> GetAvailableStockAsync(Product product, CancellationToken ct = default)
    {
        var location = await GetShippingLocationAsync(ct);
        return await GetAvailableStockForLocationAsync(new GetStockForLocationParameters
        {
            Product = product,
            CountryCode = location.CountryCode,
            RegionCode = location.RegionCode
        }, ct);
    }

    public async Task<int> GetAvailableStockForLocationAsync(GetStockForLocationParameters parameters, CancellationToken ct = default)
    {
        var providerCapabilities = await GetEnabledProviderCapabilitiesAsync(ct);
        var allowedWarehouseIds = await GetAllowedWarehouseIdsAsync(ct);
        return await GetAvailableStockForLocationInternalAsync(
            parameters.Product,
            parameters.CountryCode,
            parameters.RegionCode,
            providerCapabilities,
            allowedWarehouseIds,
            ct);
    }

    public async Task<bool> CanShipToCustomerAsync(Product product, CancellationToken ct = default)
    {
        var location = await GetShippingLocationAsync(ct);
        var providerCapabilities = await GetEnabledProviderCapabilitiesAsync(ct);
        var allowedWarehouseIds = await GetAllowedWarehouseIdsAsync(ct);
        return CanShipToLocation(product, location.CountryCode, location.RegionCode, providerCapabilities, allowedWarehouseIds);
    }

    public async Task<ProductLocationAvailability> GetProductAvailabilityAsync(
        Product product,
        int quantity = 1,
        CancellationToken ct = default)
    {
        var location = await GetShippingLocationAsync(ct);
        return await GetProductAvailabilityForLocationAsync(new ProductAvailabilityParameters
        {
            Product = product,
            CountryCode = location.CountryCode,
            RegionCode = location.RegionCode,
            Quantity = quantity
        }, ct);
    }

    public async Task<Dictionary<Guid, ProductLocationAvailability>> GetProductsAvailabilityAsync(
        IReadOnlyCollection<Product> products,
        int quantity = 1,
        CancellationToken ct = default)
    {
        var results = new Dictionary<Guid, ProductLocationAvailability>(products.Count);
        if (products.Count == 0)
        {
            return results;
        }

        var location = await GetShippingLocationAsync(ct);
        var countryCode = location.CountryCode;
        var regionCode = location.RegionCode;
        var providerCapabilities = await GetEnabledProviderCapabilitiesAsync(ct);
        var allowedWarehouseIds = await GetAllowedWarehouseIdsAsync(ct);
        var (showStockLevels, lowStockThreshold) = await GetStockLevelSettingsAsync(ct);
        var (culture, localizedStrings) = await GetLocalizationContextAsync(ct);
        string? cachedCountryName = null;

        foreach (var product in products)
        {
            if (product == null || results.ContainsKey(product.Id))
            {
                continue;
            }

            var canShipToLocation = CanShipToLocation(product, countryCode, regionCode, providerCapabilities, allowedWarehouseIds);
            if (!canShipToLocation)
            {
                if (cachedCountryName == null)
                {
                    var countries = await localityCatalog.GetCountriesAsync(ct);
                    var country = countries.FirstOrDefault(c => c.Code.Equals(countryCode, StringComparison.OrdinalIgnoreCase));
                    cachedCountryName = country?.Name ?? countryCode;
                }

                results[product.Id] = new ProductLocationAvailability(
                    CanShipToLocation: false,
                    HasStock: false,
                    AvailableStock: 0,
                    StatusMessage: FormatLocalized(
                        localizedStrings,
                        culture,
                        "widget.notAvailableInCountry",
                        "Not available in {0}",
                        cachedCountryName),
                    ShowStockLevels: showStockLevels,
                    AllowBackorder: false,
                    MaxOrderableQuantity: 0)
                {
                    LowStockThreshold = lowStockThreshold
                };
                continue;
            }

            var availableStock = await GetAvailableStockForLocationInternalAsync(
                product,
                countryCode,
                regionCode,
                providerCapabilities,
                allowedWarehouseIds,
                ct);
            var hasUnlimitedStock = availableStock == int.MaxValue;
            var hasImmediateStock = hasUnlimitedStock || availableStock >= quantity;
            var (allowBackorder, maxBackorderOrderable) = hasUnlimitedStock
                ? (false, (int?)null)
                : await GetBackorderCapacityForLocationAsync(
                    product,
                    countryCode,
                    regionCode,
                    providerCapabilities,
                    allowedWarehouseIds,
                    ct);
            var isBackorder = false;
            var hasStock = hasImmediateStock;

            if (!hasImmediateStock &&
                allowBackorder &&
                (!maxBackorderOrderable.HasValue || maxBackorderOrderable.Value >= quantity))
            {
                hasStock = true;
                isBackorder = true;
            }

            int? maxOrderableQuantity = hasUnlimitedStock
                ? null
                : allowBackorder
                    ? (!maxBackorderOrderable.HasValue
                        ? null
                        : Math.Max(Math.Max(0, availableStock), maxBackorderOrderable.Value))
                    : Math.Max(0, availableStock);

            var isPreOrder = product.IsPreOrder;
            var expectedReleaseUtc = product.ExpectedReleaseDateUtc;
            var statusMessage = BuildAvailabilityStatusMessage(
                hasUnlimitedStock,
                availableStock,
                quantity,
                hasStock,
                isBackorder,
                isPreOrder,
                expectedReleaseUtc,
                showStockLevels,
                culture,
                localizedStrings);

            results[product.Id] = new ProductLocationAvailability(
                CanShipToLocation: true,
                HasStock: hasStock,
                AvailableStock: hasUnlimitedStock ? 0 : availableStock,
                StatusMessage: statusMessage,
                ShowStockLevels: showStockLevels,
                IsBackorder: isBackorder,
                IsPreOrder: isPreOrder,
                ExpectedReleaseDateUtc: expectedReleaseUtc,
                AllowBackorder: allowBackorder,
                MaxOrderableQuantity: maxOrderableQuantity)
            {
                LowStockThreshold = lowStockThreshold
            };
        }

        return results;
    }

    public async Task<ProductLocationAvailability> GetProductAvailabilityForLocationAsync(
        ProductAvailabilityParameters parameters,
        CancellationToken ct = default)
    {
        var product = parameters.Product;
        var countryCode = parameters.CountryCode;
        var regionCode = parameters.RegionCode;
        var quantity = parameters.Quantity;

        var providerCapabilities = await GetEnabledProviderCapabilitiesAsync(ct);
        var allowedWarehouseIds = await GetAllowedWarehouseIdsAsync(ct);
        var (culture, localizedStrings) = await GetLocalizationContextAsync(ct);
        var canShipToLocation = CanShipToLocation(product, countryCode, regionCode, providerCapabilities, allowedWarehouseIds);
        var (showStockLevels, lowStockThreshold) = await GetStockLevelSettingsAsync(ct);

        if (!canShipToLocation)
        {
            // Get country name for message
            var countries = await localityCatalog.GetCountriesAsync(ct);
            var country = countries.FirstOrDefault(c => c.Code.Equals(countryCode, StringComparison.OrdinalIgnoreCase));
            var countryName = country?.Name ?? countryCode;

            return new ProductLocationAvailability(
                CanShipToLocation: false,
                HasStock: false,
                AvailableStock: 0,
                StatusMessage: FormatLocalized(
                    localizedStrings,
                    culture,
                    "widget.notAvailableInCountry",
                    "Not available in {0}",
                    countryName),
                ShowStockLevels: showStockLevels,
                AllowBackorder: false,
                MaxOrderableQuantity: 0)
            {
                LowStockThreshold = lowStockThreshold
            };
        }

        var availableStock = await GetAvailableStockForLocationInternalAsync(product, countryCode, regionCode, providerCapabilities, allowedWarehouseIds, ct);
        var hasUnlimitedStock = availableStock == int.MaxValue;
        var hasImmediateStock = hasUnlimitedStock || availableStock >= quantity;
        var (allowBackorder, maxBackorderOrderable) = hasUnlimitedStock
            ? (false, (int?)null)
            : await GetBackorderCapacityForLocationAsync(
                product,
                countryCode,
                regionCode,
                providerCapabilities,
                allowedWarehouseIds,
                ct);
        var isBackorder = false;
        var hasStock = hasImmediateStock;

        if (!hasImmediateStock &&
            allowBackorder &&
            (!maxBackorderOrderable.HasValue || maxBackorderOrderable.Value >= quantity))
        {
            hasStock = true;
            isBackorder = true;
        }

        int? maxOrderableQuantity = hasUnlimitedStock
            ? null
            : allowBackorder
                ? (!maxBackorderOrderable.HasValue
                    ? null
                    : Math.Max(Math.Max(0, availableStock), maxBackorderOrderable.Value))
                : Math.Max(0, availableStock);

        var isPreOrder = product.IsPreOrder;
        var expectedReleaseUtc = product.ExpectedReleaseDateUtc;
        var statusMessage = BuildAvailabilityStatusMessage(
            hasUnlimitedStock,
            availableStock,
            quantity,
            hasStock,
            isBackorder,
            isPreOrder,
            expectedReleaseUtc,
            showStockLevels,
            culture,
            localizedStrings);

        return new ProductLocationAvailability(
            CanShipToLocation: true,
            HasStock: hasStock,
            AvailableStock: hasUnlimitedStock ? 0 : availableStock, // Don't expose int.MaxValue
            StatusMessage: statusMessage,
            ShowStockLevels: showStockLevels,
            IsBackorder: isBackorder,
            IsPreOrder: isPreOrder,
            ExpectedReleaseDateUtc: expectedReleaseUtc,
            AllowBackorder: allowBackorder,
            MaxOrderableQuantity: maxOrderableQuantity)
        {
            LowStockThreshold = lowStockThreshold
        };
    }

    private async Task<(IReadOnlySet<string>? EnabledProviderKeys, IReadOnlyDictionary<string, bool>? UsesLiveRatesLookup, bool HasAnyLiveRateProvider)>
        GetEnabledProviderCapabilitiesAsync(CancellationToken ct)
    {
        if (_shippingProviderManager == null)
        {
            return (null, null, false);
        }

        var providers = await _shippingProviderManager.GetEnabledProvidersAsync(ct) ?? [];
        var enabledProviderKeys = providers
            .Select(p => p.Provider.Metadata.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var usesLiveRatesLookup = providers.ToDictionary(
            p => p.Provider.Metadata.Key,
            p => p.Provider.Metadata.ConfigCapabilities?.UsesLiveRates == true,
            StringComparer.OrdinalIgnoreCase);
        var hasAnyLiveRateProvider = usesLiveRatesLookup.Values.Any(v => v);

        return (enabledProviderKeys, usesLiveRatesLookup, hasAnyLiveRateProvider);
    }

    private async Task<IReadOnlySet<Guid>?> GetAllowedWarehouseIdsAsync(CancellationToken ct)
    {
        if (multiStoreService == null || storeContext == null)
        {
            return null;
        }

        return await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, ct);
    }

    private async Task<int> GetAvailableStockForLocationInternalAsync(
        Product product,
        string countryCode,
        string? regionCode,
        (IReadOnlySet<string>? EnabledProviderKeys, IReadOnlyDictionary<string, bool>? UsesLiveRatesLookup, bool HasAnyLiveRateProvider) providerCapabilities,
        IReadOnlySet<Guid>? allowedWarehouseIds,
        CancellationToken ct)
    {
        if (product.ProductRoot?.IsDigitalProduct == true)
        {
            return int.MaxValue;
        }

        allowedWarehouseIds = await LimitToLinkedWarehousesAsync(product, allowedWarehouseIds, ct);
        if (product.IsBundle &&
            product.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents &&
            productBundleService != null)
        {
            var eligibleWarehouses = product.ProductRoot?.ProductRootWarehouses
                .Select(prw => prw.Warehouse)
                .Where(w => w != null && (allowedWarehouseIds == null || allowedWarehouseIds.Contains(w.Id)))
                .Select(w => w!)
                .DistinctBy(w => w.Id)
                .ToList() ?? [];

            if (product.ProductRoot?.ProductRootWarehouses is not { Count: > 0 } && product.ProductWarehouses is { Count: > 0 })
            {
                eligibleWarehouses = product.ProductWarehouses
                    .Select(pw => pw.Warehouse)
                    .Where(w => w != null && (allowedWarehouseIds == null || allowedWarehouseIds.Contains(w.Id)))
                    .Select(w => w!)
                    .DistinctBy(w => w.Id)
                    .ToList();
            }

            var totalBundleStock = 0;
            foreach (var warehouse in eligibleWarehouses)
            {
                if (!CanWarehouseServeLocation(warehouse, countryCode, regionCode)) continue;
                if (!CanWarehouseShipProductToLocation(product, warehouse, countryCode, regionCode, providerCapabilities)) continue;

                var whFloor = await productBundleService.CalculateBundleAvailableStockAsync(product.Id, warehouse.Id, ct);
                if (whFloor == int.MaxValue)
                {
                    return int.MaxValue;
                }

                if (whFloor > 0)
                {
                    totalBundleStock += whFloor;
                }
            }

            return totalBundleStock;
        }

        return GetAvailableStockForLocation(product, countryCode, regionCode, providerCapabilities, allowedWarehouseIds);
    }

    /// <summary>
    /// Checkout sells only from the warehouses that are linked to the product. An empty list on the product means that
    /// none is linked or that the list was not loaded, so the database decides. Products with a loaded list cost no query.
    /// </summary>
    private async Task<IReadOnlySet<Guid>?> LimitToLinkedWarehousesAsync(
        Product product,
        IReadOnlySet<Guid>? allowedWarehouseIds,
        CancellationToken ct)
    {
        if (efCoreScopeProvider == null ||
            product.ProductRoot?.ProductRootWarehouses is { Count: > 0 } ||
            product.ProductWarehouses is not { Count: > 0 })
        {
            return allowedWarehouseIds;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var linkedWarehouseIds = await scope.ExecuteWithContextAsync(async db =>
            await db.ProductRootWarehouses
                .AsNoTracking()
                .Where(prw => prw.ProductRootId == product.ProductRootId)
                .Select(prw => prw.WarehouseId)
                .ToListAsync(ct));
        scope.Complete();
        return linkedWarehouseIds.Where(id => allowedWarehouseIds == null || allowedWarehouseIds.Contains(id)).ToHashSet();
    }

    private int GetAvailableStockForLocation(
        Product product,
        string countryCode,
        string? regionCode,
        (IReadOnlySet<string>? EnabledProviderKeys, IReadOnlyDictionary<string, bool>? UsesLiveRatesLookup, bool HasAnyLiveRateProvider) providerCapabilities,
        IReadOnlySet<Guid>? allowedWarehouseIds)
    {
        if (product.ProductWarehouses == null || product.ProductWarehouses.Count == 0)
        {
            // Checkout sells a physical product only from a warehouse that has a stock record for the variant.
            // A digital product needs no warehouse. Without the product root it is not known which of the two this is.
            return product.ProductRoot is { IsDigitalProduct: false } ? 0 : int.MaxValue;
        }

        // Scope to ProductRootWarehouses when loaded, matching WarehouseService.SelectWarehouseForProduct
        var rootWarehouseIds = product.ProductRoot?.ProductRootWarehouses is { Count: > 0 }
            ? product.ProductRoot.ProductRootWarehouses.Select(prw => prw.WarehouseId).ToHashSet()
            : null;

        var totalStock = 0;
        var hasUnlimitedStock = false;

        foreach (var pw in product.ProductWarehouses)
        {
            if (pw.Warehouse == null) continue;

            if (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(pw.WarehouseId))
            {
                continue;
            }

            if (rootWarehouseIds != null && !rootWarehouseIds.Contains(pw.WarehouseId))
            {
                continue;
            }

            // Check if this warehouse can serve the customer's location
            if (!CanWarehouseServeLocation(pw.Warehouse, countryCode, regionCode)) continue;

            // Check if this warehouse has at least one eligible shipping option (or live-rate carrier) when shipping options are loaded
            if (!CanWarehouseShipProductToLocation(product, pw.Warehouse, countryCode, regionCode, providerCapabilities))
            {
                continue;
            }

            if (!pw.TrackStock)
            {
                hasUnlimitedStock = true;
                break;
            }

            var availableStock = pw.Stock - pw.ReservedStock;
            if (availableStock > 0)
            {
                totalStock += availableStock;
            }
        }

        return hasUnlimitedStock ? int.MaxValue : totalStock;
    }

    private async Task<(bool AllowBackorder, int? MaxBackorderOrderable)> GetBackorderCapacityForLocationAsync(
        Product product,
        string countryCode,
        string? regionCode,
        (IReadOnlySet<string>? EnabledProviderKeys, IReadOnlyDictionary<string, bool>? UsesLiveRatesLookup, bool HasAnyLiveRateProvider) providerCapabilities,
        IReadOnlySet<Guid>? allowedWarehouseIds,
        CancellationToken ct)
    {
        allowedWarehouseIds = await LimitToLinkedWarehousesAsync(product, allowedWarehouseIds, ct);
        if (product.IsBundle &&
            product.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents &&
            productBundleService != null)
        {
            var eligibleWarehouses = product.ProductRoot?.ProductRootWarehouses
                .Select(prw => prw.Warehouse)
                .Where(w => w != null && (allowedWarehouseIds == null || allowedWarehouseIds.Contains(w.Id)))
                .Select(w => w!)
                .DistinctBy(w => w.Id)
                .ToList() ?? [];

            if (product.ProductRoot?.ProductRootWarehouses is not { Count: > 0 } && product.ProductWarehouses is { Count: > 0 })
            {
                eligibleWarehouses = product.ProductWarehouses
                    .Select(pw => pw.Warehouse)
                    .Where(w => w != null && (allowedWarehouseIds == null || allowedWarehouseIds.Contains(w.Id)))
                    .Select(w => w!)
                    .DistinctBy(w => w.Id)
                    .ToList();
            }

            var allowBundleBackorder = false;
            var maxBundleOrderable = 0;

            foreach (var warehouse in eligibleWarehouses)
            {
                if (!CanWarehouseServeLocation(warehouse, countryCode, regionCode)) continue;
                if (!CanWarehouseShipProductToLocation(product, warehouse, countryCode, regionCode, providerCapabilities)) continue;

                var capacity = await productBundleService.CalculateBundleStockCapacityAsync(product.Id, warehouse.Id, ct: ct);
                if (!capacity.AllowsBackorder)
                {
                    continue;
                }

                allowBundleBackorder = true;
                if (!capacity.MaxOrderableQuantity.HasValue)
                {
                    return (true, null);
                }

                if (capacity.MaxOrderableQuantity.Value > maxBundleOrderable)
                {
                    maxBundleOrderable = capacity.MaxOrderableQuantity.Value;
                }
            }

            return allowBundleBackorder ? (true, maxBundleOrderable) : (false, 0);
        }

        if (product.ProductWarehouses == null || product.ProductWarehouses.Count == 0)
        {
            return (false, 0);
        }

        var rootWarehouseIds = product.ProductRoot?.ProductRootWarehouses is { Count: > 0 }
            ? product.ProductRoot.ProductRootWarehouses.Select(prw => prw.WarehouseId).ToHashSet()
            : null;

        var allowBackorder = false;
        long maxReservable = 0;

        foreach (var pw in product.ProductWarehouses)
        {
            if (pw.Warehouse == null || !pw.TrackStock || !pw.AllowBackorder) continue;
            if (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(pw.WarehouseId)) continue;
            if (rootWarehouseIds != null && !rootWarehouseIds.Contains(pw.WarehouseId)) continue;
            if (!CanWarehouseServeLocation(pw.Warehouse, countryCode, regionCode)) continue;
            if (!CanWarehouseShipProductToLocation(product, pw.Warehouse, countryCode, regionCode, providerCapabilities)) continue;

            allowBackorder = true;
            if (!pw.BackorderLimit.HasValue)
            {
                return (true, null);
            }

            var reservable = Math.Max(0L, (long)pw.Stock + pw.BackorderLimit.Value - pw.ReservedStock);
            if (reservable > maxReservable)
            {
                maxReservable = reservable;
            }
        }

        return allowBackorder
            ? (true, (int)Math.Min(int.MaxValue, maxReservable))
            : (false, 0);
    }

    private async Task<(CultureInfo Culture, IReadOnlyDictionary<string, string> Strings)> GetLocalizationContextAsync(CancellationToken ct)
    {
        var currentCulture = CultureInfo.CurrentUICulture;
        var culture = currentCulture == null || string.IsNullOrWhiteSpace(currentCulture.Name)
            ? CultureInfo.InvariantCulture
            : currentCulture;
        var cacheKey = $"merchello:StorefrontLocStrings:{culture.Name}";
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext?.Items.TryGetValue(cacheKey, out var cached) == true &&
            cached is IReadOnlyDictionary<string, string> cachedDict)
        {
            return (culture, cachedDict);
        }

        IReadOnlyDictionary<string, string> strings = checkoutLocalizationService != null
            ? await checkoutLocalizationService.GetLocalizedStringsAsync(culture.Name, ct)
            : CheckoutLocalizationService.GetEmbeddedStringsForCulture(culture.Name);

        if (httpContext != null)
        {
            httpContext.Items[cacheKey] = strings;
        }

        return (culture, strings);
    }

    private static string FormatLocalized(
        IReadOnlyDictionary<string, string> strings,
        CultureInfo culture,
        string key,
        string fallback,
        params object[] args)
    {
        var template = strings.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val)
            ? val
            : fallback;
        return args.Length > 0 ? string.Format(culture, template, args) : template;
    }

    private static string BuildAvailabilityStatusMessage(
        bool hasUnlimitedStock,
        int availableStock,
        int requestedQuantity,
        bool hasStock,
        bool isBackorder,
        bool isPreOrder,
        DateTime? expectedReleaseUtc,
        bool showStockLevels,
        CultureInfo culture,
        IReadOnlyDictionary<string, string> strings)
    {
        var formattedRelease = expectedReleaseUtc.HasValue
            ? LineItemDisplayExtensions.FormatUtcReleaseDate(expectedReleaseUtc.Value, culture)
            : null;

        if (isPreOrder && hasStock)
        {
            return formattedRelease != null
                ? FormatLocalized(strings, culture, "checkout.preOrderExpected", "Pre-Order — Expected {0}", formattedRelease)
                : FormatLocalized(strings, culture, "checkout.preOrder", "Pre-Order");
        }

        if (isBackorder)
        {
            return formattedRelease != null
                ? FormatLocalized(strings, culture, "checkout.backorderExpected", "Backorder — Expected {0}", formattedRelease)
                : FormatLocalized(strings, culture, "checkout.availableOnBackorder", "Available on Backorder");
        }

        if (hasUnlimitedStock)
        {
            return FormatLocalized(strings, culture, "widget.inStock", "In Stock");
        }

        if (availableStock <= 0)
        {
            return FormatLocalized(strings, culture, "widget.outOfStock", "Out of Stock");
        }

        if (availableStock < requestedQuantity)
        {
            return showStockLevels
                ? FormatLocalized(strings, culture, "widget.onlyAvailable", "Only {0} available", availableStock)
                : FormatLocalized(strings, culture, "widget.notEnoughStock", "Not enough in stock");
        }

        return FormatLocalized(strings, culture, "widget.inStock", "In Stock");
    }

    private bool CanWarehouseShipProductToLocation(
        Product product,
        Warehouses.Models.Warehouse warehouse,
        string countryCode,
        string? regionCode,
        (IReadOnlySet<string>? EnabledProviderKeys, IReadOnlyDictionary<string, bool>? UsesLiveRatesLookup, bool HasAnyLiveRateProvider) providerCapabilities)
    {
        // Determine base options scoped to this warehouse
        var productWarehouseOptions = product.ShippingOptions
            .Where(so => so.WarehouseId == Guid.Empty || so.WarehouseId == warehouse.Id)
            .ToList();
        var warehouseOptions = warehouse.ShippingOptions?.ToList() ?? [];
        var baseOptions = productWarehouseOptions.Count > 0 ? productWarehouseOptions : warehouseOptions;

        // If no shipping options are loaded on this warehouse or product, fall back to warehouse region check
        if (baseOptions.Count == 0)
        {
            return true;
        }

        var allowedOptions = product.GetAllowedShippingOptions(baseOptions)
            .Where(so => so.IsEnabled)
            .ToList();

        var eligibleOptions = shippingOptionEligibilityService.GetEligibleOptions(
            allowedOptions,
            countryCode,
            regionCode,
            providerCapabilities.EnabledProviderKeys,
            providerCapabilities.UsesLiveRatesLookup);

        if (eligibleOptions.Count > 0)
        {
            return true;
        }

        // Dynamic live-rate carriers (FedEx, UPS, etc.) can fulfill when allowed by product and enabled for this warehouse
        if ((product.ProductRoot?.AllowExternalCarrierShipping ?? true) &&
            providerCapabilities.HasAnyLiveRateProvider)
        {
            var providerConfigs = warehouse.ProviderConfigs;
            if (providerCapabilities.UsesLiveRatesLookup != null)
            {
                foreach (var (providerKey, usesLiveRates) in providerCapabilities.UsesLiveRatesLookup)
                {
                    if (!usesLiveRates) continue;

                    var config = providerConfigs.FirstOrDefault(c =>
                        string.Equals(c.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase));
                    if (config == null || config.IsEnabled)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private bool CanShipToLocation(
        Product product,
        string countryCode,
        string? regionCode,
        (IReadOnlySet<string>? EnabledProviderKeys, IReadOnlyDictionary<string, bool>? UsesLiveRatesLookup, bool HasAnyLiveRateProvider) providerCapabilities,
        IReadOnlySet<Guid>? allowedWarehouseIds)
    {
        // Digital products do not require physical shipping
        if (product.ProductRoot?.IsDigitalProduct == true)
        {
            return true;
        }

        // First check: Gather warehouses associated with this product (scoped to store-allowed & ProductRootWarehouses when loaded)
        var rawRootWarehouses = product.ProductRoot?.ProductRootWarehouses?
            .Where(prw => prw.Warehouse != null)
            .Select(prw => prw.Warehouse!)
            .ToList() ?? [];
        var hasAnyAssignedWarehouses = rawRootWarehouses.Count > 0 ||
            (product.ProductWarehouses != null && product.ProductWarehouses.Any(pw => pw.Warehouse != null));

        var rootWarehouses = allowedWarehouseIds != null
            ? rawRootWarehouses.Where(w => allowedWarehouseIds.Contains(w.Id)).ToList()
            : rawRootWarehouses;

        var rootWarehouseIds = rawRootWarehouses.Count > 0
            ? rootWarehouses.Select(w => w.Id).ToHashSet()
            : null;

        // An exploded bundle ships from the records of its components, so a record of its own says nothing.
        var usesOwnRecords = rootWarehouses.Count == 0 ||
            !product.IsBundle ||
            product.BundleFulfilmentMode != BundleFulfilmentMode.ExplodeComponents;
        List<Warehouses.Models.Warehouse> associatedWarehouses;
        if (usesOwnRecords && product.ProductWarehouses != null && product.ProductWarehouses.Count > 0)
        {
            associatedWarehouses = product.ProductWarehouses
                .Where(pw => pw.Warehouse != null &&
                             (allowedWarehouseIds == null || allowedWarehouseIds.Contains(pw.WarehouseId)) &&
                             (rootWarehouseIds == null || rootWarehouseIds.Contains(pw.WarehouseId)))
                .Select(pw => pw.Warehouse!)
                .DistinctBy(w => w.Id)
                .ToList();

            // If ProductRootWarehouses was loaded with ShippingOptions while ProductWarehouses' Warehouse copies didn't, enrich
            if (rootWarehouses.Count > 0)
            {
                var rootById = rootWarehouses.ToDictionary(w => w.Id);
                associatedWarehouses = associatedWarehouses
                    .Select(w => w.ShippingOptions.Count == 0 && rootById.TryGetValue(w.Id, out var rootWh) && rootWh.ShippingOptions.Count > 0
                        ? rootWh
                        : w)
                    .ToList();
            }
        }
        else if (rootWarehouses.Count > 0)
        {
            associatedWarehouses = rootWarehouses;
        }
        else
        {
            associatedWarehouses = [];
        }

        // If the product had warehouse assignments but NONE are allowed in the active store, it cannot ship here
        if (hasAnyAssignedWarehouses && associatedWarehouses.Count == 0 && allowedWarehouseIds != null)
        {
            return false;
        }

        if (associatedWarehouses.Count > 0)
        {
            var servingWarehouses = associatedWarehouses
                .Where(w => CanWarehouseServeLocation(w, countryCode, regionCode))
                .ToList();

            if (servingWarehouses.Count == 0)
            {
                return false;
            }

            // At least one region-serving warehouse must be able to ship this product to the location
            return servingWarehouses.Any(w =>
                CanWarehouseShipProductToLocation(product, w, countryCode, regionCode, providerCapabilities));
        }

        // No warehouse restrictions - check product-level shipping options if loaded
        var allowedOptions = product.GetAllowedShippingOptions()
            .Where(so => so.IsEnabled)
            .ToList();
        var eligibleOptions = shippingOptionEligibilityService.GetEligibleOptions(
            allowedOptions,
            countryCode,
            regionCode,
            providerCapabilities.EnabledProviderKeys,
            providerCapabilities.UsesLiveRatesLookup);

        if (eligibleOptions.Count > 0)
        {
            return true;
        }

        if ((product.ProductRoot?.AllowExternalCarrierShipping ?? true) &&
            providerCapabilities.HasAnyLiveRateProvider)
        {
            return true;
        }

        if (product.GetAllowedShippingOptions().Any())
        {
            // Shipping options exist but none are enabled/eligible for this destination
            return false;
        }

        // No shipping options configured/loaded on product - unrestricted
        return true;
    }

    private static bool CanWarehouseServeLocation(
        Warehouses.Models.Warehouse warehouse,
        string countryCode,
        string? regionCode) =>
        string.IsNullOrWhiteSpace(regionCode)
            ? warehouse.CanServeCountry(countryCode)
            : warehouse.CanServeRegion(countryCode, regionCode);

    public async Task<decimal> GetExchangeRateAsync(CancellationToken ct = default)
    {
        var currencyContext = await GetCurrencyContextAsync(ct);
        return currencyContext.ExchangeRate;
    }

    public async Task<decimal> ConvertToCustomerCurrencyAsync(decimal amount, CancellationToken ct = default)
    {
        var currencyContext = await GetCurrencyContextAsync(ct);
        if (currencyContext.ExchangeRate == 1.0m)
        {
            return amount;
        }

        var converted = amount * currencyContext.ExchangeRate;

        // Round to the appropriate decimal places for the customer's validated currency
        return currencyService.Round(converted, currencyContext.CurrencyCode);
    }

    public async Task<StorefrontCurrencyContext> GetCurrencyContextAsync(CancellationToken ct = default)
    {
        var httpContext = httpContextAccessor.HttpContext;
        var currencyOverrideKey = ScopeKey(CurrencyOverrideKeyPrefix);
        string? requestedCurrencyCode = null;

        if (httpContext?.Items.TryGetValue(currencyOverrideKey, out var overrideCurrency) == true
            && overrideCurrency is string overrideValue
            && !string.IsNullOrWhiteSpace(overrideValue))
        {
            requestedCurrencyCode = overrideValue;
        }

        if (string.IsNullOrWhiteSpace(requestedCurrencyCode)
            && httpContext?.Request.Cookies.TryGetValue(CurrencyCookieName, out var cookieCurrency) == true
            && !string.IsNullOrWhiteSpace(cookieCurrency))
        {
            requestedCurrencyCode = cookieCurrency;
        }

        return await ResolveValidatedCurrencyContextAsync(requestedCurrencyCode, ct);
    }

    private async Task<StorefrontCurrencyContext> ResolveValidatedCurrencyContextAsync(
        string? requestedCurrencyCode,
        CancellationToken ct)
    {
        var effectiveSettings = await GetEffectiveSettingsAsync(ct);
        var storeCurrencyCode = effectiveSettings.StoreCurrencyCode;
        var normalizedRequested = IsValidCurrencyCode(requestedCurrencyCode)
            ? requestedCurrencyCode!.Trim().ToUpperInvariant()
            : storeCurrencyCode;

        if (!normalizedRequested.Equals(storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            var supportedCurrencies = currencyService.GetSupportedCurrencies();
            if (supportedCurrencies is { Count: > 0 } &&
                !supportedCurrencies.Any(c => string.Equals(c.Code, normalizedRequested, StringComparison.OrdinalIgnoreCase)))
            {
                normalizedRequested = storeCurrencyCode;
            }
        }

        if (normalizedRequested.Equals(storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            var storeCurrency = currencyService.GetCurrency(storeCurrencyCode);
            return new StorefrontCurrencyContext(
                storeCurrency.Code,
                storeCurrency.Symbol,
                storeCurrency.DecimalPlaces,
                1.0m,
                storeCurrencyCode);
        }

        var rate = await exchangeRateCache.GetRateAsync(storeCurrencyCode, normalizedRequested, ct);
        if (!rate.HasValue || rate.Value <= 0m)
        {
            // No valid exchange rate available — fall back to store currency so store amounts are not shown with a foreign symbol
            var storeCurrency = currencyService.GetCurrency(storeCurrencyCode);
            return new StorefrontCurrencyContext(
                storeCurrency.Code,
                storeCurrency.Symbol,
                storeCurrency.DecimalPlaces,
                1.0m,
                storeCurrencyCode);
        }

        var targetCurrency = currencyService.GetCurrency(normalizedRequested);
        return new StorefrontCurrencyContext(
            targetCurrency.Code,
            targetCurrency.Symbol,
            targetCurrency.DecimalPlaces,
            rate.Value,
            storeCurrencyCode);
    }

    public async Task<StorefrontDisplayContext> GetDisplayContextAsync(CancellationToken ct = default)
    {
        // Cache per-request to avoid repeated tax provider/currency lookups within the same HTTP request
        var httpContext = httpContextAccessor.HttpContext;
        var displayContextCacheKey = ScopeKey(DisplayContextCacheKeyPrefix);
        if (httpContext?.Items.TryGetValue(displayContextCacheKey, out var cached) == true && cached is StorefrontDisplayContext cachedContext)
            return cachedContext;

        var shippingLocation = await GetShippingLocationAsync(ct);
        var displayContext = await BuildDisplayContextForLocationAsync(
            shippingLocation.CountryCode,
            shippingLocation.RegionCode,
            ct);
        httpContext?.Items[displayContextCacheKey] = displayContext;
        return displayContext;
    }

    public async Task<StorefrontDisplayContext> GetDisplayContextForLocationAsync(
        string countryCode,
        string? regionCode = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return await GetDisplayContextAsync(ct);
        }

        var normalizedCountry = countryCode.Trim().ToUpperInvariant();
        var normalizedRegion = string.IsNullOrWhiteSpace(regionCode) ? null : regionCode.Trim().ToUpperInvariant();

        var currentDisplay = await GetDisplayContextAsync(ct);
        if (string.Equals(currentDisplay.TaxCountryCode, normalizedCountry, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(currentDisplay.TaxRegionCode, normalizedRegion, StringComparison.OrdinalIgnoreCase))
        {
            return currentDisplay;
        }

        return await BuildDisplayContextForLocationAsync(normalizedCountry, normalizedRegion, ct);
    }

    private async Task<StorefrontDisplayContext> BuildDisplayContextForLocationAsync(
        string countryCode,
        string? regionCode,
        CancellationToken ct)
    {
        var currencyContext = await GetCurrencyContextAsync(ct);

        var shippingTaxConfiguration = await taxProviderManager.GetShippingTaxConfigurationAsync(
            countryCode,
            regionCode,
            ct) ?? Tax.Providers.Models.ShippingTaxConfigurationResult.NotTaxed();
        var isShippingTaxed = shippingTaxConfiguration.Mode != Tax.Providers.Models.ShippingTaxMode.NotTaxed;
        var shippingTaxRate = shippingTaxConfiguration.Mode == Tax.Providers.Models.ShippingTaxMode.FixedRate
            ? shippingTaxConfiguration.Rate
            : null;
        var effectiveSettings = await GetEffectiveSettingsAsync(ct);
        var displayPricesIncTax = effectiveSettings.DisplayPricesIncTax;
        var catalogPricesIncludeTax = effectiveSettings.PricesIncludeTax;
        var shippingPricesIncludeTax = effectiveSettings.ShippingPricesIncludeTax;
        var crossBorderHomeTaxCountryCode = effectiveSettings.GetCrossBorderHomeTaxCountryCode();

        if (marketService != null && !string.IsNullOrWhiteSpace(countryCode))
        {
            var activeMarket = await marketService.ResolveMarketForCountryAsync(countryCode, ct);
            if (activeMarket != null)
            {
                catalogPricesIncludeTax = activeMarket.PricesIncludeTax ?? catalogPricesIncludeTax;
                shippingPricesIncludeTax = activeMarket.ShippingPricesIncludeTax ?? shippingPricesIncludeTax;
            }
        }

        var resolvedHomeCountry = !string.IsNullOrWhiteSpace(crossBorderHomeTaxCountryCode)
            ? crossBorderHomeTaxCountryCode
            : effectiveSettings.HomeTaxCountryCode;
        if (string.IsNullOrWhiteSpace(resolvedHomeCountry))
        {
            resolvedHomeCountry = effectiveSettings.DefaultShippingCountry ?? Constants.FallbackCountryCode;
        }

        decimal? configuredHomeShippingTaxRate = null;
        if (shippingPricesIncludeTax)
        {
            configuredHomeShippingTaxRate = HomeShippingTaxRateHelper.ResolveHomeShippingTaxRate(
                await taxProviderManager.GetShippingTaxConfigurationAsync(resolvedHomeCountry, null, ct));
        }

        var homeShippingTaxRate = shippingPricesIncludeTax && CrossBorderTax.ReplacesHomeTax(crossBorderHomeTaxCountryCode, countryCode)
            ? configuredHomeShippingTaxRate
            : null;

        return new StorefrontDisplayContext(
            currencyContext.CurrencyCode,
            currencyContext.CurrencySymbol,
            currencyContext.DecimalPlaces,
            currencyContext.ExchangeRate,
            currencyContext.StoreCurrencyCode,
            displayPricesIncTax || catalogPricesIncludeTax,
            countryCode,
            regionCode,
            IsShippingTaxable: isShippingTaxed,
            ShippingTaxRate: shippingTaxRate,
            ShippingTaxMode: shippingTaxConfiguration.Mode,
            CatalogPricesIncludeTax: catalogPricesIncludeTax,
            ShippingPricesIncludeTax: shippingPricesIncludeTax)
        {
            CrossBorderHomeTaxCountryCode = crossBorderHomeTaxCountryCode,
            CrossBorderHomeShippingTaxRate = homeShippingTaxRate,
            HomeShippingTaxRate = configuredHomeShippingTaxRate
        };
    }

    private async Task<MerchelloSettings> GetEffectiveSettingsAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return _settings;
        }

        var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
        return runtime.Merchello;
    }

    private static bool IsValidCurrencyCode(string? currencyCode)
    {
        if (string.IsNullOrWhiteSpace(currencyCode))
        {
            return false;
        }

        var trimmed = currencyCode.Trim();
        return trimmed.Length == 3 && trimmed.All(char.IsAsciiLetter);
    }

    public async Task<BasketLocationAvailability> GetBasketAvailabilityAsync(
        string? countryCode = null,
        string? regionCode = null,
        CancellationToken ct = default)
    {
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);

        if (basket == null || basket.LineItems.Count == 0)
        {
            return new BasketLocationAvailability(AllItemsAvailable: true, Items: []);
        }

        return await GetBasketAvailabilityAsync(basket.LineItems, countryCode, regionCode, ct);
    }

    public async Task<BasketLocationAvailability> GetBasketAvailabilityAsync(
        IReadOnlyList<LineItem> lineItems,
        string? countryCode = null,
        string? regionCode = null,
        CancellationToken ct = default)
    {
        if (lineItems.Count == 0)
        {
            return new BasketLocationAvailability(AllItemsAvailable: true, Items: []);
        }

        // Get the location to check - use provided or current customer location
        var location = string.IsNullOrWhiteSpace(countryCode)
            ? await GetShippingLocationAsync(ct)
            : new ShippingLocation(countryCode, countryCode, regionCode, null);

        var productIds = lineItems
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        var products = productIds.Count > 0
            ? await productService.GetVariantsByIds(productIds, ct)
            : [];
        var productLookup = products.ToDictionary(p => p.Id);

        var providerCapabilities = await GetEnabledProviderCapabilitiesAsync(ct);
        var allowedWarehouseIds = await GetAllowedWarehouseIdsAsync(ct);
        var (showStockLevels, _) = await GetStockLevelSettingsAsync(ct);
        var (culture, localizedStrings) = await GetLocalizationContextAsync(ct);
        string? resolvedCountryName = null;

        // Track remaining immediate stock and cumulative requested quantities across multiple lines sharing the same variant
        var remainingStockByProductId = new Dictionary<Guid, int>();
        var cumulativeQuantityByProductId = new Dictionary<Guid, int>();
        var backorderCapacityByProductId = new Dictionary<Guid, (bool AllowBackorder, int? MaxBackorderOrderable)>();
        var canShipByProductId = new Dictionary<Guid, bool>();

        List<BasketItemLocationAvailability> items = [];
        var allAvailable = true;

        foreach (var lineItem in lineItems.Where(li => li.ProductId.HasValue))
        {
            var productId = lineItem.ProductId!.Value;
            if (!productLookup.TryGetValue(productId, out var product))
            {
                items.Add(new BasketItemLocationAvailability(
                    LineItemId: lineItem.Id,
                    ProductId: productId,
                    CanShipToLocation: false,
                    HasStock: false,
                    StatusMessage: "Product not found"));
                allAvailable = false;
                continue;
            }

            if (!canShipByProductId.TryGetValue(productId, out var canShip))
            {
                canShip = CanShipToLocation(product, location.CountryCode, location.RegionCode, providerCapabilities, allowedWarehouseIds);
                canShipByProductId[productId] = canShip;
            }

            if (!canShip)
            {
                if (resolvedCountryName == null)
                {
                    var countries = await localityCatalog.GetCountriesAsync(ct);
                    var country = countries.FirstOrDefault(c => c.Code.Equals(location.CountryCode, StringComparison.OrdinalIgnoreCase));
                    resolvedCountryName = country?.Name ?? location.CountryCode;
                }

                items.Add(new BasketItemLocationAvailability(
                    LineItemId: lineItem.Id,
                    ProductId: productId,
                    CanShipToLocation: false,
                    HasStock: false,
                    StatusMessage: FormatLocalized(
                        localizedStrings,
                        culture,
                        "widget.notAvailableInCountry",
                        "Not available in {0}",
                        resolvedCountryName)));
                allAvailable = false;
                continue;
            }

            if (!remainingStockByProductId.TryGetValue(productId, out var remainingStock))
            {
                remainingStock = await GetAvailableStockForLocationInternalAsync(product, location.CountryCode, location.RegionCode, providerCapabilities, allowedWarehouseIds, ct);
                remainingStockByProductId[productId] = remainingStock;
            }

            var cumulativeQuantity = cumulativeQuantityByProductId.GetValueOrDefault(productId) + lineItem.Quantity;
            cumulativeQuantityByProductId[productId] = cumulativeQuantity;

            var hasUnlimitedStock = remainingStock == int.MaxValue;
            var hasImmediateStock = hasUnlimitedStock || remainingStock >= lineItem.Quantity;
            var hasStock = hasImmediateStock;
            var isBackorder = false;

            if (!hasImmediateStock)
            {
                if (!backorderCapacityByProductId.TryGetValue(productId, out var backorderCapacity))
                {
                    backorderCapacity = await GetBackorderCapacityForLocationAsync(
                        product,
                        location.CountryCode,
                        location.RegionCode,
                        providerCapabilities,
                        allowedWarehouseIds,
                        ct);
                    backorderCapacityByProductId[productId] = backorderCapacity;
                }

                if (backorderCapacity.AllowBackorder &&
                    (!backorderCapacity.MaxBackorderOrderable.HasValue ||
                     backorderCapacity.MaxBackorderOrderable.Value >= cumulativeQuantity))
                {
                    hasStock = true;
                    isBackorder = true;
                }
            }

            var isPreOrder = product.IsPreOrder;
            var expectedReleaseUtc = product.ExpectedReleaseDateUtc;
            var statusMessage = BuildAvailabilityStatusMessage(
                hasUnlimitedStock,
                remainingStock,
                lineItem.Quantity,
                hasStock,
                isBackorder,
                isPreOrder,
                expectedReleaseUtc,
                showStockLevels,
                culture,
                localizedStrings);

            if (!hasUnlimitedStock)
            {
                remainingStockByProductId[productId] = Math.Max(0, remainingStock - lineItem.Quantity);
            }

            if (!hasStock) allAvailable = false;

            items.Add(new BasketItemLocationAvailability(
                LineItemId: lineItem.Id,
                ProductId: productId,
                CanShipToLocation: true,
                HasStock: hasStock,
                StatusMessage: statusMessage,
                IsBackorder: isBackorder,
                IsPreOrder: isPreOrder,
                ExpectedReleaseDateUtc: expectedReleaseUtc));
        }

        return new BasketLocationAvailability(AllItemsAvailable: allAvailable, Items: items);
    }

    private async Task<(bool ShowStockLevels, int LowStockThreshold)> GetStockLevelSettingsAsync(CancellationToken ct)
    {
        const string cacheKey = "merchello:StockLevelSettings";
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext?.Items.TryGetValue(cacheKey, out var cached) == true && cached is ValueTuple<bool, int> cachedValue)
        {
            return cachedValue;
        }

        var settings = _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello
            : _settings;
        var stockLevels = (settings.ShowStockLevels, settings.LowStockThreshold);
        httpContext?.Items[cacheKey] = stockLevels;
        return stockLevels;
    }
}
