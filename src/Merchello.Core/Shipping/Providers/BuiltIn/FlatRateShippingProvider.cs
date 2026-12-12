using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Shipping.Providers.BuiltIn;

/// <summary>
/// Built-in provider that calculates shipping rates using ShippingOption/ShippingCost tables.
/// Returns each ShippingOption as a separate service level with weight-based surcharges.
/// </summary>
public class FlatRateShippingProvider(
    IOptions<MerchelloSettings> settings,
    IExchangeRateCache exchangeRateCache,
    ICurrencyService currencyService,
    IPostcodeMatcher postcodeMatcher,
    IShippingCostResolver? shippingCostResolver = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : ShippingProviderBase(currencyService)
{
    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IExchangeRateCache _exchangeRateCache = exchangeRateCache;
    private readonly ICurrencyService _currencyService = currencyService;
    private readonly IPostcodeMatcher _postcodeMatcher = postcodeMatcher;
    private readonly IShippingCostResolver _shippingCostResolver = shippingCostResolver ?? new ShippingCostResolver(postcodeMatcher);
    /// <inheritdoc />
    public override ShippingProviderMetadata Metadata { get; } = new()
    {
        Key = "flat-rate",
        DisplayName = "Flat Rate Shipping",
        Icon = "icon-truck",
        Description = "Configure flat shipping rates based on destination country and region with optional weight-based surcharges.",
        SupportsRealTimeRates = false,
        SupportsTracking = false,
        SupportsLabelGeneration = false,
        SupportsDeliveryDateSelection = true,
        SupportsInternational = true,
        RequiresFullAddress = false,
        ConfigCapabilities = new ProviderConfigCapabilities
        {
            HasLocationBasedCosts = true,
            HasWeightTiers = true,
            UsesLiveRates = false,
            RequiresGlobalConfig = false
        }
    };

    /// <inheritdoc />
    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetMethodConfigFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new ProviderConfigurationField
            {
                Key = "name",
                Label = "Method Name",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "e.g., Standard Shipping"
            },
            new ProviderConfigurationField
            {
                Key = "fixedCost",
                Label = "Fixed Cost",
                FieldType = ConfigurationFieldType.Currency,
                IsRequired = false,
                Description = "Fallback when no destination-specific rate matches (0 = free shipping)."
            },
            new ProviderConfigurationField
            {
                Key = "daysFrom",
                Label = "Min Delivery Days",
                FieldType = ConfigurationFieldType.Number,
                DefaultValue = "3"
            },
            new ProviderConfigurationField
            {
                Key = "daysTo",
                Label = "Max Delivery Days",
                FieldType = ConfigurationFieldType.Number,
                DefaultValue = "5"
            },
            new ProviderConfigurationField
            {
                Key = "isNextDay",
                Label = "Next Day Delivery",
                FieldType = ConfigurationFieldType.Checkbox,
                Description = "Enable for next-day delivery options"
            }
        ]);
    }

    /// <inheritdoc />
    public override bool IsAvailableFor(ShippingQuoteRequest request)
    {
        return request.Items.Any(item => item.IsShippable);
    }

    /// <inheritdoc />
    public override async Task<ShippingRateQuote?> GetRatesAsync(
        ShippingQuoteRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailableFor(request))
        {
            return null;
        }

        var shippableItems = request.Items.Where(i => i.IsShippable).ToList();
        List<string> errors = [];
        var storeCurrency = storeSettingsService != null
            ? (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.StoreCurrencyCode
            : _settings.StoreCurrencyCode;
        var requestCurrency = !string.IsNullOrWhiteSpace(request.CurrencyCode)
            ? request.CurrencyCode.Trim().ToUpperInvariant()
            : storeCurrency;
        decimal? storeToRequestRate = null;
        if (!string.Equals(storeCurrency, requestCurrency, StringComparison.OrdinalIgnoreCase))
        {
            storeToRequestRate = await _exchangeRateCache.GetRateAsync(storeCurrency, requestCurrency, cancellationToken);
            if (!storeToRequestRate.HasValue || storeToRequestRate.Value <= 0m)
            {
                errors.Add($"No exchange rate available to convert shipping costs from {storeCurrency} to {requestCurrency}.");
                storeToRequestRate = null;
            }
        }

        if (!string.Equals(storeCurrency, requestCurrency, StringComparison.OrdinalIgnoreCase) && storeToRequestRate == null)
        {
            return new ShippingRateQuote
            {
                ProviderKey = Metadata.Key,
                ProviderName = Metadata.DisplayName,
                Metadata = Metadata,
                ServiceLevels = [],
                Errors = errors
            };
        }

        // Find shipping options that can service ALL items in this request
        var commonOptions = FindCommonShippingOptions(shippableItems);

        if (commonOptions.Count == 0)
        {
            errors.Add($"No shipping options available for all items to {request.CountryCode}.");
            return new ShippingRateQuote
            {
                ProviderKey = Metadata.Key,
                ProviderName = Metadata.DisplayName,
                Metadata = Metadata,
                ServiceLevels = [],
                Errors = errors
            };
        }

        // Calculate total weight and quantity for tier lookup
        var totalWeightKg = shippableItems.Sum(item => item.TotalWeightKg ?? 0);
        var totalQuantity = shippableItems.Sum(item => Math.Max(0, item.Quantity));

        // Build service levels from common options
        List<ShippingServiceLevel> serviceLevels = [];

        foreach (var option in commonOptions)
        {
            var (cost, isBlocked, itemErrors) = CalculateOptionCost(
                option,
                totalWeightKg,
                request.ItemsSubtotal,
                request.ItemsTax,
                totalQuantity,
                request.CountryCode,
                request.RegionCode,
                request.PostalCode,
                request.CurrencyCode);

            errors.AddRange(itemErrors);

            // Skip blocked options (postcode rule)
            if (isBlocked)
                continue;

            if (cost.HasValue)
            {
                var totalCost = Math.Max(0m, cost.Value);
                totalCost = storeToRequestRate.HasValue
                    ? _currencyService.Round(totalCost * storeToRequestRate.Value, requestCurrency)
                    : _currencyService.Round(totalCost, requestCurrency);

                serviceLevels.Add(new ShippingServiceLevel
                {
                    ServiceCode = $"flat-{option.Id}",
                    ServiceName = option.Name ?? "Standard Shipping",
                    TotalCost = Math.Max(0, totalCost),
                    CurrencyCode = requestCurrency,
                    TransitTime = option.DaysFrom == option.DaysTo
                        ? TimeSpan.FromDays(option.DaysFrom)
                        : null,
                    EstimatedDeliveryDate = CalculateEstimatedDelivery(option),
                    Description = BuildServiceDescription(option),
                    ExtendedProperties = new Dictionary<string, string>
                    {
                        ["ShippingOptionId"] = option.Id.ToString(),
                        ["IsNextDay"] = option.IsNextDay.ToString()
                    }
                });
            }
        }

        // Sort by cost (cheapest first)
        serviceLevels = serviceLevels.OrderBy(sl => sl.TotalCost).ToList();

        var quote = new ShippingRateQuote
        {
            ProviderKey = Metadata.Key,
            ProviderName = Metadata.DisplayName,
            Metadata = Metadata,
            ServiceLevels = serviceLevels,
            Errors = errors
        };

        return quote;
    }

    /// <summary>
    /// Find shipping options that ALL items in the basket can use.
    /// </summary>
    private static List<ShippingOptionSnapshot> FindCommonShippingOptions(List<ShippingQuoteItem> items)
    {
        if (items.Count == 0)
            return [];

        // Start with first item's shipping options that can ship to destination
        var firstItem = items[0];
        var commonOptions = firstItem.ProductSnapshot?.ShippingOptions
            .Where(o => o.CanShipToDestination)
            .ToList() ?? [];

        // Intersect with each subsequent item's options
        foreach (var item in items.Skip(1))
        {
            var itemOptionIds = item.ProductSnapshot?.ShippingOptions
                .Where(o => o.CanShipToDestination)
                .Select(o => o.Id)
                .ToHashSet() ?? [];

            commonOptions = commonOptions
                .Where(o => itemOptionIds.Contains(o.Id))
                .ToList();

            if (commonOptions.Count == 0)
                break;
        }

        return commonOptions;
    }

    /// <summary>
    /// Calculate the total cost for a shipping option: base/price/quantity tier cost + weight tier surcharge + postcode surcharge.
    /// Returns IsBlocked=true if a postcode rule blocks delivery.
    /// </summary>
    private (decimal? Cost, bool IsBlocked, List<string> Errors) CalculateOptionCost(
        ShippingOptionSnapshot option,
        decimal totalWeightKg,
        decimal orderSubTotal,
        decimal orderTax,
        int itemQuantity,
        string countryCode,
        string? regionCode,
        string? postalCode,
        string? currencyCode)
    {
        List<string> errors = [];

        // 1. Check postcode rules FIRST
        var postcodeResult = _postcodeMatcher.EvaluateRules(postalCode, countryCode, option.PostcodeRules);

        if (postcodeResult.IsBlocked)
        {
            // Return blocked - this option should be excluded
            return (null, true, errors);
        }

        // 2. Resolve price tier or quantity tier rate if configured, falling back to pre-resolved destination cost
        decimal? tierCost = null;
        if (option.PriceTiers.Count > 0)
        {
            var priceTiers = option.PriceTiers
                .Select(t => new ShippingPriceTier
                {
                    CountryCode = t.CountryCode,
                    RegionCode = t.RegionCode,
                    MinOrderTotal = t.MinOrderTotal,
                    MaxOrderTotal = t.MaxOrderTotal,
                    RateMode = t.RateMode,
                    Rate = t.Rate,
                    IncludeTaxInThreshold = t.IncludeTaxInThreshold
                })
                .ToList();
            tierCost = _shippingCostResolver.ResolvePriceTierCost(
                priceTiers,
                orderSubTotal,
                orderTax,
                countryCode,
                regionCode,
                currencyCode);
        }

        if (!tierCost.HasValue && option.QuantityTiers.Count > 0)
        {
            var quantityTiers = option.QuantityTiers
                .Select(t => new ShippingQuantityTier
                {
                    CountryCode = t.CountryCode,
                    RegionCode = t.RegionCode,
                    MinQuantity = t.MinQuantity,
                    MaxQuantity = t.MaxQuantity,
                    RateMode = t.RateMode,
                    Rate = t.Rate
                })
                .ToList();
            tierCost = _shippingCostResolver.ResolveQuantityTierCost(
                quantityTiers,
                itemQuantity,
                countryCode,
                regionCode);
        }

        var baseCost = tierCost ?? option.DestinationCost;

        if (!baseCost.HasValue)
        {
            errors.Add($"No base shipping cost configured for '{option.Name}' to {countryCode}.");
            return (null, false, errors);
        }

        // 3. Get weight tier surcharge via centralized ShippingCostResolver (single source of truth)
        var weightTiers = option.WeightTiers
            .Select(t => new ShippingWeightTier
            {
                CountryCode = t.CountryCode,
                RegionCode = t.RegionCode,
                MinWeightKg = t.MinWeightKg,
                MaxWeightKg = t.MaxWeightKg,
                Surcharge = t.Surcharge
            })
            .ToList();
        var weightSurcharge = _shippingCostResolver.ResolveWeightTierSurcharge(
            weightTiers,
            totalWeightKg,
            countryCode,
            regionCode);

        // 4. Add postcode surcharge from matching rule
        var postcodeSurcharge = postcodeResult.Surcharge;

        // 5. Total = base/tier + weight surcharge + postcode surcharge
        var totalCost = baseCost.Value + weightSurcharge + postcodeSurcharge;

        return (totalCost, false, errors);
    }

    private static DateTime? CalculateEstimatedDelivery(ShippingOptionSnapshot option)
    {
        if (option.IsNextDay)
        {
            var now = DateTime.UtcNow;
            if (option.NextDayCutOffTime.HasValue)
            {
                return now.TimeOfDay < option.NextDayCutOffTime.Value
                    ? now.Date.AddDays(1)
                    : now.Date.AddDays(2);
            }

            return now.Date.AddDays(1);
        }

        return option.DaysTo > 0
            ? DateTime.UtcNow.Date.AddDays(option.DaysTo)
            : null;
    }

    private static string BuildServiceDescription(ShippingOptionSnapshot option)
    {
        if (option.IsNextDay)
            return "Next day delivery";

        if (option.DaysFrom == option.DaysTo)
            return option.DaysFrom == 1
                ? "Delivery in 1 business day"
                : $"Delivery in {option.DaysFrom} business days";

        return $"Delivery in {option.DaysFrom}-{option.DaysTo} business days";
    }
}
