using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Single source of truth for basket subtotal, discount, tax, and shipping total calculations.
/// </summary>
public class BasketCalculationService(
    ILineItemService lineItemService,
    IShippingQuoteService shippingQuoteService,
    IExchangeRateCache exchangeRateCache,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> settings,
    ILogger<BasketCalculationService> logger,
    ITaxProviderManager? taxProviderManager = null,
    ITaxService? taxService = null,
    ITaxOrchestrationService? taxOrchestrationService = null,
    ICountryCurrencyMappingService? countryCurrencyMappingService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IShippingProviderManager? shippingProviderManager = null,
    ICustomerService? customerService = null) : IBasketCalculationService
{
    private readonly MerchelloSettings _settings = settings.Value;

    /// <inheritdoc />
    public async Task CalculateBasketAsync(
        CalculateBasketParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var basket = parameters.Basket;
        var countryCode = parameters.CountryCode;

        // When no sellable items remain, reset all totals and short-circuit.
        var hasSellableItems = basket.LineItems.Any(li =>
            li.LineItemType is LineItemType.Product or LineItemType.Custom);

        if (!hasSellableItems)
        {
            basket.SubTotal = 0;
            basket.Discount = 0;
            basket.AdjustedSubTotal = 0;
            basket.Tax = 0;
            basket.Shipping = 0;
            basket.Total = 0;
            basket.EffectiveShippingTaxRate = null;
            basket.IsTaxEstimated = false;
            basket.TaxEstimationReason = null;
            basket.AvailableShippingQuotes = [];
            basket.Errors = basket.Errors.Where(e => !e.IsShippingError).ToList();
            return;
        }

        // Resolve country code from settings if not provided
        var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
        var resolvedCountryCode = countryCode ?? effectiveSettings.DefaultShippingCountry ?? "US";
        var stateCode = !string.IsNullOrWhiteSpace(parameters.RegionCode)
            ? parameters.RegionCode
            : basket.ShippingAddress.CountyState.RegionCode;
        basket.IsTaxEstimated = false;
        basket.TaxEstimationReason = null;

        // Resolve location-specific tax rates for basket line items
        if (taxService != null && !string.IsNullOrWhiteSpace(resolvedCountryCode))
        {
            await ResolveLineItemTaxRatesAsync(
                basket.LineItems, resolvedCountryCode, stateCode, cancellationToken);
        }

        basket.Errors = basket.Errors.Where(error => !error.IsShippingError).ToList();

        decimal shippingCost;
        decimal taxableShippingCost;

        if (parameters.ShippingAmountOverride.HasValue)
        {
            // Shipping was already resolved via order grouping (multi-warehouse aware).
            // Do not call single-basket GetQuotesAsync here: its cross-product option intersection
            // produces false "No shipping options available for all items" errors on multi-warehouse baskets.
            basket.AvailableShippingQuotes = [];
            shippingCost = Math.Max(0m, parameters.ShippingAmountOverride.Value);
            taxableShippingCost = parameters.TaxableShippingAmountOverride.HasValue
                ? Math.Clamp(parameters.TaxableShippingAmountOverride.Value, 0m, shippingCost)
                : shippingCost;
        }
        else
        {
            var shippingQuotes = (await shippingQuoteService
                .GetQuotesAsync(basket, resolvedCountryCode, stateCode, cancellationToken))
                .ToList();

            basket.AvailableShippingQuotes = shippingQuotes;

            foreach (var quoteError in shippingQuotes.SelectMany(q => q.Errors))
            {
                basket.Errors.Add(new BasketError
                {
                    Message = quoteError,
                    IsShippingError = true
                });
            }

            if (basket.Shipping > 0)
            {
                shippingCost = basket.Shipping;
                taxableShippingCost = parameters.TaxableShippingAmountOverride.HasValue
                    ? Math.Clamp(parameters.TaxableShippingAmountOverride.Value, 0m, shippingCost)
                    : shippingCost;
            }
            else
            {
                // Pick the single cheapest service level across all providers (never sum across competing providers)
                var cheapestQuote = shippingQuotes
                    .SelectMany(q => q.ServiceLevels.Select(level => new { Quote = q, Level = level }))
                    .OrderBy(x => x.Level.TotalCost)
                    .FirstOrDefault();

                shippingCost = cheapestQuote != null ? Math.Max(0m, cheapestQuote.Level.TotalCost) : 0m;
                var cheapestIncludesTax = cheapestQuote?.Quote.Metadata?.RatesIncludeTax == true;
                taxableShippingCost = parameters.TaxableShippingAmountOverride.HasValue
                    ? Math.Clamp(parameters.TaxableShippingAmountOverride.Value, 0m, shippingCost)
                    : (cheapestIncludesTax ? 0m : shippingCost);
            }
        }

        var currencyCode = effectiveSettings.StoreCurrencyCode;

        var providerCountryCode = countryCode ?? basket.ShippingAddress.CountryCode;
        var taxShippingAddress = BuildTaxAddressForBasket(basket, providerCountryCode, stateCode);
        var taxableLineItems = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
            basket.LineItems,
            currencyService,
            currencyCode);
        var netTaxableShippingForProvider = LineItemTaxCalculationExtensions.CalculateNetTaxableShipping(
            basket.LineItems,
            shippingCost,
            taxableShippingCost,
            currencyService,
            currencyCode);

        var (isTaxExempt, taxExemptionNumber) = await ResolveCustomerTaxExemptionAsync(basket, cancellationToken);
        var effectiveNetTaxableShipping = isTaxExempt ? 0m : netTaxableShippingForProvider;

        var orchestrationResult = taxOrchestrationService != null
            ? await taxOrchestrationService.CalculateAsync(
                new TaxOrchestrationRequest
                {
                    ShippingAddress = taxShippingAddress,
                    BillingAddress = basket.BillingAddress,
                    CurrencyCode = currencyCode,
                    LineItems = taxableLineItems,
                    ShippingAmount = effectiveNetTaxableShipping,
                    CustomerId = basket.CustomerId,
                    CustomerEmail = basket.BillingAddress.Email,
                    IsTaxExempt = isTaxExempt,
                    TaxExemptionNumber = taxExemptionNumber,
                    TransactionDate = DateTime.UtcNow,
                    AllowEstimate = true
                },
                cancellationToken)
            : TaxOrchestrationResult.Centralized();

        if (!orchestrationResult.Success)
        {
            orchestrationResult = TaxOrchestrationResult.Centralized(
                isEstimated: true,
                estimationReason: "ProviderUnavailable",
                warnings: [orchestrationResult.ErrorMessage ?? "Tax provider unavailable. Using estimated tax."]);
        }

        if (!orchestrationResult.UseCentralizedCalculation && orchestrationResult.ProviderResult != null)
        {
            ApplyProviderLineResultsToLineItems(basket.LineItems, orchestrationResult.ProviderResult.LineResults);

            // Keep centralized discount/subtotal logic, but tax total is provider-authoritative.
            var baseResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
            {
                LineItems = basket.LineItems,
                ShippingAmount = shippingCost,
                TaxableShippingAmount = isTaxExempt ? 0m : taxableShippingCost,
                CurrencyCode = currencyCode,
                IsShippingTaxable = false,
                ShippingTaxRate = 0m,
                IsTaxExempt = isTaxExempt
            });

            basket.SubTotal = baseResult.SubTotal;
            basket.Discount = baseResult.Discount;
            basket.AdjustedSubTotal = baseResult.AdjustedSubTotal;
            basket.Tax = isTaxExempt ? 0m : currencyService.Round(orchestrationResult.ProviderResult.TotalTax, currencyCode);
            basket.Shipping = shippingCost;
            basket.TaxableShipping = isTaxExempt ? 0m : taxableShippingCost;
            basket.Total = currencyService.Round(
                basket.AdjustedSubTotal + basket.Tax + baseResult.NetShipping,
                currencyCode);
            basket.EffectiveShippingTaxRate = !isTaxExempt && effectiveNetTaxableShipping > 0
                ? Math.Round((orchestrationResult.ProviderResult.ShippingTax / effectiveNetTaxableShipping) * 100m, 4)
                : null;
            basket.IsTaxEstimated = orchestrationResult.ProviderResult.IsEstimated;
            basket.TaxEstimationReason = orchestrationResult.ProviderResult.IsEstimated
                ? orchestrationResult.ProviderResult.EstimationReason
                : null;
            return;
        }

        var shippingTaxConfiguration = isTaxExempt
            ? ShippingTaxConfigurationResult.NotTaxed()
            : await ResolveShippingTaxConfigurationAsync(
                resolvedCountryCode,
                stateCode,
                cancellationToken);

        var isShippingTaxable = !isTaxExempt && (parameters.IsShippingTaxable
            ?? shippingTaxConfiguration.Mode != ShippingTaxMode.NotTaxed);

        var shippingTaxRate = isTaxExempt
            ? 0m
            : shippingTaxConfiguration.Mode == ShippingTaxMode.FixedRate
                ? shippingTaxConfiguration.Rate
                : null;

        // Use the unified calculation method that handles product, order, and FreeShipping discounts
        var calcResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = basket.LineItems,
            ShippingAmount = shippingCost,
            TaxableShippingAmount = isTaxExempt ? 0m : taxableShippingCost,
            CurrencyCode = currencyCode,
            IsShippingTaxable = isShippingTaxable,
            ShippingTaxRate = shippingTaxRate,
            IsTaxExempt = isTaxExempt
        });

        basket.SubTotal = calcResult.SubTotal;
        basket.Discount = calcResult.Discount;
        basket.AdjustedSubTotal = calcResult.AdjustedSubTotal;
        basket.Tax = isTaxExempt ? 0m : calcResult.Tax;
        basket.Shipping = calcResult.Shipping;
        basket.TaxableShipping = isTaxExempt ? 0m : taxableShippingCost;
        basket.Total = isTaxExempt
            ? currencyService.Round(calcResult.AdjustedSubTotal + calcResult.NetShipping, currencyCode)
            : calcResult.Total;
        basket.EffectiveShippingTaxRate = isTaxExempt ? null : calcResult.EffectiveShippingTaxRate;
        basket.IsTaxEstimated = orchestrationResult.IsEstimated;
        basket.TaxEstimationReason = orchestrationResult.IsEstimated
            ? orchestrationResult.EstimationReason
            : null;
    }

    /// <inheritdoc />
    public async Task SyncBasketCurrencyToCountryAsync(
        Basket basket,
        string? countryCode,
        CancellationToken cancellationToken = default)
    {
        if (countryCurrencyMappingService == null || string.IsNullOrWhiteSpace(countryCode))
        {
            return;
        }

        var mappedCurrency = countryCurrencyMappingService.GetCurrencyForCountry(countryCode);
        if (string.IsNullOrWhiteSpace(mappedCurrency))
        {
            return;
        }

        if (string.Equals(basket.Currency, mappedCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // If mapping changes away from store currency, ensure we have a valid exchange rate.
        var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
        var storeCurrencyCode = effectiveSettings.StoreCurrencyCode;
        if (!string.Equals(storeCurrencyCode, mappedCurrency, StringComparison.OrdinalIgnoreCase))
        {
            var rate = await exchangeRateCache.GetRateAsync(storeCurrencyCode, mappedCurrency, cancellationToken);
            if (rate is null or <= 0m)
            {
                logger.LogWarning(
                    "Exchange rate unavailable for {StoreCurrency} -> {MappedCurrency}. Basket {BasketId} currency not updated.",
                    storeCurrencyCode,
                    mappedCurrency,
                    basket.Id);
                return;
            }
        }

        basket.Currency = mappedCurrency;
        basket.CurrencySymbol = currencyService.GetCurrency(mappedCurrency).Symbol;
    }

    /// <inheritdoc />
    public async Task<bool> DoesShippingProviderIncludeTaxAsync(
        string? providerKey,
        Dictionary<string, bool> cache,
        CancellationToken cancellationToken = default)
    {
        if (shippingProviderManager == null || string.IsNullOrWhiteSpace(providerKey))
        {
            return false;
        }

        if (cache.TryGetValue(providerKey, out var cached))
        {
            return cached;
        }

        var provider = await shippingProviderManager.GetProviderAsync(providerKey, requireEnabled: false, cancellationToken);
        var includesTax = provider?.Metadata.RatesIncludeTax == true;
        cache[providerKey] = includesTax;
        return includesTax;
    }

    private async Task<(bool IsTaxExempt, string? TaxExemptionNumber)> ResolveCustomerTaxExemptionAsync(
        Basket basket,
        CancellationToken cancellationToken)
    {
        if (customerService == null || !basket.CustomerId.HasValue || basket.CustomerId.Value == Guid.Empty)
        {
            return (false, null);
        }

        var customer = await customerService.GetByIdAsync(basket.CustomerId.Value, cancellationToken);
        if (customer == null || !customer.TaxExempt)
        {
            return (false, null);
        }

        return (true, string.IsNullOrWhiteSpace(customer.TaxExemptionNumber)
            ? null
            : customer.TaxExemptionNumber.Trim());
    }

    private async Task<MerchelloSettings> GetEffectiveSettingsAsync(CancellationToken ct)
    {
        if (storeSettingsService == null)
        {
            return _settings;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        return runtime.Merchello;
    }

    private async Task ResolveLineItemTaxRatesAsync(
        List<LineItem> lineItems,
        string countryCode,
        string? stateCode,
        CancellationToken cancellationToken)
    {
        var taxableItems = lineItems
            .Where(li => li.TaxGroupId.HasValue &&
                         li.TaxGroupId.Value != Guid.Empty &&
                         li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

        if (taxableItems.Count == 0)
        {
            return;
        }

        // Batch by distinct TaxGroupId (typically 1-3 per basket)
        var resolvedRates = new Dictionary<Guid, decimal>();
        foreach (var taxGroupId in taxableItems.Select(li => li.TaxGroupId!.Value).Distinct())
        {
            resolvedRates[taxGroupId] = await taxService!.GetApplicableRateAsync(
                taxGroupId, countryCode, stateCode, cancellationToken);
        }

        foreach (var item in taxableItems)
        {
            if (resolvedRates.TryGetValue(item.TaxGroupId!.Value, out var rate))
            {
                item.TaxRate = rate;
                item.IsTaxable = item.TaxGroupId.HasValue && item.TaxGroupId.Value != Guid.Empty;
            }
        }
    }

    private async Task<ShippingTaxConfigurationResult> ResolveShippingTaxConfigurationAsync(
        string countryCode,
        string? stateCode,
        CancellationToken cancellationToken)
    {
        if (taxProviderManager == null)
        {
            return ShippingTaxConfigurationResult.NotTaxed();
        }

        return await taxProviderManager.GetShippingTaxConfigurationAsync(
            countryCode,
            stateCode,
            cancellationToken)
            ?? ShippingTaxConfigurationResult.NotTaxed();
    }

    private static Address BuildTaxAddressForBasket(Basket basket, string? countryCode, string? regionCode)
    {
        var shippingAddress = basket.ShippingAddress;
        if (!string.IsNullOrWhiteSpace(countryCode) && string.IsNullOrWhiteSpace(shippingAddress.CountryCode))
        {
            shippingAddress.CountryCode = countryCode;
        }

        if (!string.IsNullOrWhiteSpace(regionCode))
        {
            shippingAddress.CountyState ??= new CountyState();
            shippingAddress.CountyState.RegionCode = regionCode;
        }

        return shippingAddress;
    }

    private static void ApplyProviderLineResultsToLineItems(
        IReadOnlyCollection<LineItem> lineItems,
        IReadOnlyCollection<LineTaxResult> lineResults)
    {
        if (lineResults.Count == 0)
        {
            return;
        }

        var taxableLineItems = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

        var byId = taxableLineItems.ToDictionary(li => li.Id);
        var bySku = taxableLineItems
            .Where(li => !string.IsNullOrWhiteSpace(li.Sku))
            .GroupBy(li => li.Sku!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new Queue<LineItem>(g), StringComparer.OrdinalIgnoreCase);

        foreach (var lineResult in lineResults)
        {
            LineItem? lineItem = null;

            if (lineResult.LineItemId.HasValue && byId.TryGetValue(lineResult.LineItemId.Value, out var byIdItem))
            {
                lineItem = byIdItem;
            }
            else if (!string.IsNullOrWhiteSpace(lineResult.Sku)
                     && bySku.TryGetValue(lineResult.Sku, out var bySkuItems)
                     && bySkuItems.Count > 0)
            {
                lineItem = bySkuItems.Dequeue();
            }

            if (lineItem == null)
            {
                continue;
            }

            lineItem.TaxRate = lineResult.TaxRate;
            lineItem.IsTaxable = lineResult.IsTaxable;
        }
    }
}
