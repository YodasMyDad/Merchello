using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Providers.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Settings.Models;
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
using Merchello.Core.Warehouses.Services.Interfaces;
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
    ICustomerService? customerService = null,
    IPaymentProviderManager? paymentProviderManager = null,
    IWarehouseService? warehouseService = null,
    IPriceAdjusterPipeline? priceAdjusterPipeline = null,
    IPriceFreezerService? priceFreezerService = null) : IBasketCalculationService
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
            basket.PaymentFee = null;
            basket.PaymentFeeTax = 0m;
            basket.Total = 0;
            basket.EffectiveShippingTaxRate = null;
            basket.IsTaxEstimated = false;
            basket.TaxEstimationReason = null;
            basket.AvailableShippingQuotes = [];
            basket.AppliedPriceAdjustments = [];
            basket.Errors = basket.Errors.Where(e => !e.IsShippingError).ToList();
            return;
        }

        // Resolve country code from settings if not provided
        var runtimeSettings = await GetEffectiveRuntimeSettingsAsync(cancellationToken);
        var effectiveSettings = runtimeSettings?.Merchello ?? _settings;

        // Thaw any expired frozen basket line prices (or all frozen prices if price freezing was disabled)
        if (priceFreezerService != null && basket.LineItems.Any(li => li.FrozenUnitPrice.HasValue))
        {
            await priceFreezerService.ThawPricesAsync(new ThawPricesParameters
            {
                Basket = basket,
                FreezeDurationMinutes = effectiveSettings.PriceFreezeDurationMinutes,
                Force = !effectiveSettings.FreezeBasketPrices,
                RefreshFromCatalog = true
            }, cancellationToken);
        }
        var resolvedCountryCode = countryCode ?? effectiveSettings.DefaultShippingCountry ?? "US";
        var stateCode = !string.IsNullOrWhiteSpace(parameters.RegionCode)
            ? parameters.RegionCode
            : basket.ShippingAddress.CountyState.RegionCode;
        basket.IsTaxEstimated = false;
        basket.TaxEstimationReason = null;

        // Resolve effective tax country/region (Origin vs Destination)
        var taxSource = effectiveSettings.TaxCalculationSource;
        Address? originAddress = null;
        var taxCountryCode = resolvedCountryCode;
        var taxStateCode = stateCode;
        if (taxSource == TaxCalculationSource.Origin)
        {
            originAddress = await ResolveOriginTaxAddressAsync(runtimeSettings?.DefaultWarehouseId, effectiveSettings, cancellationToken);
            if (!string.IsNullOrWhiteSpace(originAddress?.CountryCode))
            {
                taxCountryCode = originAddress.CountryCode;
                taxStateCode = originAddress.CountyState?.RegionCode;
            }
        }

        // Resolve location-specific tax rates for basket line items
        if (taxService != null && !string.IsNullOrWhiteSpace(taxCountryCode))
        {
            await ResolveLineItemTaxRatesAsync(
                basket.LineItems, taxCountryCode, taxStateCode, cancellationToken);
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
        var netTaxableShippingForProvider = LineItemTaxCalculationExtensions.CalculateNetTaxableShipping(
            basket.LineItems,
            shippingCost,
            taxableShippingCost,
            currencyService,
            currencyCode);
        var (isTaxExempt, taxExemptionNumber) = await ResolveCustomerTaxExemptionAsync(basket, cancellationToken);
        var effectiveNetTaxableShipping = isTaxExempt ? 0m : netTaxableShippingForProvider;
        var roundingMode = effectiveSettings.OrderRoundingMode;
        // Let Market-specific PricesIncludeTax override store-level gross pricing when a Market is bound
        var pricesIncludeTax = basket.MarketId.HasValue
            ? basket.PricesIncludeTax
            : effectiveSettings.PricesIncludeTax;
        var shippingPricesIncludeTax = effectiveSettings.ShippingPricesIncludeTax;
        var enableCrossBorderDynamicVat = effectiveSettings.EnableCrossBorderDynamicVat;
        basket.PricesIncludeTax = pricesIncludeTax;

        var taxableLineItems = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
            basket.LineItems,
            currencyService,
            currencyCode,
            pricesIncludeTax);

        Dictionary<Guid, decimal>? homeTaxRatesByGroup = null;
        decimal? homeTaxRate = null;
        if ((pricesIncludeTax || shippingPricesIncludeTax) && taxService != null)
        {
            var homeCountry = !string.IsNullOrWhiteSpace(effectiveSettings.HomeTaxCountryCode)
                ? effectiveSettings.HomeTaxCountryCode
                : (effectiveSettings.DefaultShippingCountry ?? Constants.FallbackCountryCode);

            homeTaxRatesByGroup = new Dictionary<Guid, decimal>();
            foreach (var groupId in basket.LineItems
                         .Where(li => li.TaxGroupId.HasValue && li.TaxGroupId.Value != Guid.Empty)
                         .Select(li => li.TaxGroupId!.Value)
                         .Distinct())
            {
                homeTaxRatesByGroup[groupId] = await taxService.GetApplicableRateAsync(groupId, homeCountry, null, cancellationToken);
            }

            if (shippingPricesIncludeTax && taxProviderManager != null)
            {
                var homeShipConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(homeCountry, null, cancellationToken);
                if (homeShipConfig is { Mode: ShippingTaxMode.FixedRate, Rate: > 0m })
                {
                    homeTaxRate = homeShipConfig.Rate;
                }
            }

            homeTaxRate ??= homeTaxRatesByGroup.Values.FirstOrDefault(r => r > 0m) is > 0m and var firstRate
                ? firstRate
                : null;
        }

        // Persist or restore selected payment method in basket ProtectedExtendedDataJson so recalculations
        // triggered outside SelectPaymentMethodAsync (e.g., shipping/discount updates) never drop basket.PaymentFee.
        var protectedData = basket.GetProtectedExtendedData();
        var effectivePaymentProviderAlias = parameters.SelectedPaymentProviderAlias;
        var effectivePaymentMethodAlias = parameters.SelectedPaymentMethodAlias;
        if (!string.IsNullOrWhiteSpace(effectivePaymentProviderAlias))
        {
            protectedData["SelectedPaymentProviderAlias"] = effectivePaymentProviderAlias.Trim();
            if (!string.IsNullOrWhiteSpace(effectivePaymentMethodAlias))
            {
                protectedData["SelectedPaymentMethodAlias"] = effectivePaymentMethodAlias.Trim();
            }
            else
            {
                protectedData.Remove("SelectedPaymentMethodAlias");
            }
            basket.SetProtectedExtendedData(protectedData);
        }
        else if (protectedData.TryGetValue("SelectedPaymentProviderAlias", out var savedProv) &&
                 !string.IsNullOrWhiteSpace(savedProv))
        {
            effectivePaymentProviderAlias = savedProv;
            protectedData.TryGetValue("SelectedPaymentMethodAlias", out effectivePaymentMethodAlias);
        }

        // Resolve optional payment method fee config if a payment method is selected
        var paymentFeeConfig = await ResolvePaymentMethodFeeConfigAsync(
            effectivePaymentProviderAlias,
            effectivePaymentMethodAlias,
            cancellationToken);

        var orchestrationResult = taxOrchestrationService != null
            ? await taxOrchestrationService.CalculateAsync(
                new TaxOrchestrationRequest
                {
                    ShippingAddress = taxShippingAddress,
                    BillingAddress = basket.BillingAddress,
                    OriginAddress = originAddress,
                    TaxCalculationSource = taxSource,
                    CurrencyCode = currencyCode,
                    LineItems = taxableLineItems,
                    ShippingAmount = effectiveNetTaxableShipping,
                    CustomerId = basket.CustomerId,
                    CustomerEmail = basket.BillingAddress.Email,
                    IsTaxExempt = isTaxExempt,
                    TaxExemptionNumber = taxExemptionNumber,
                    TransactionDate = DateTime.UtcNow,
                    AllowEstimate = true,
                    PricesIncludeTax = pricesIncludeTax,
                    ShippingPricesIncludeTax = shippingPricesIncludeTax,
                    HomeTaxRate = homeTaxRate,
                    HomeTaxRatesByGroup = homeTaxRatesByGroup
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

            // Keep centralized discount/subtotal/gross-VAT-stripping logic, while tax total is provider-authoritative.
            var baseResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
            {
                LineItems = basket.LineItems,
                ShippingAmount = shippingCost,
                TaxableShippingAmount = isTaxExempt ? 0m : taxableShippingCost,
                CurrencyCode = currencyCode,
                IsShippingTaxable = false,
                ShippingTaxRate = 0m,
                IsTaxExempt = isTaxExempt,
                RoundingMode = roundingMode,
                PricesIncludeTax = pricesIncludeTax,
                ShippingPricesIncludeTax = shippingPricesIncludeTax,
                EnableCrossBorderDynamicVat = enableCrossBorderDynamicVat,
                HomeTaxRatesByGroup = homeTaxRatesByGroup
            });

            var providerBaseTax = isTaxExempt ? 0m : currencyService.Round(orchestrationResult.ProviderResult.TotalTax, currencyCode);
            var providerShippingTax = isTaxExempt ? 0m : currencyService.Round(orchestrationResult.ProviderResult.ShippingTax, currencyCode);
            var providerExclusiveTaxToAdd = pricesIncludeTax
                ? (shippingPricesIncludeTax ? 0m : providerShippingTax)
                : (shippingPricesIncludeTax ? Math.Max(0m, providerBaseTax - providerShippingTax) : providerBaseTax);
            var preFeePayableTotal = currencyService.Round(baseResult.AdjustedSubTotal + providerExclusiveTaxToAdd + baseResult.NetShipping, currencyCode);
            var (paymentFee, paymentFeeTax) = await CalculatePaymentFeeAndTaxAsync(
                paymentFeeConfig,
                preFeePayableTotal,
                isTaxExempt,
                taxCountryCode,
                taxStateCode,
                currencyCode,
                cancellationToken);

            // Apply PaymentFeeReward discounts if present on basket
            var rawFeeDisc = basket.LineItems.Where(li => li.IsPaymentFeeDiscount()).Sum(d => Math.Abs(d.Amount));
            if (paymentFee > 0m && rawFeeDisc > 0m)
            {
                var appliedFeeDisc = currencyService.Round(Math.Min(rawFeeDisc, paymentFee), currencyCode);
                var ratio = paymentFee > 0m ? Math.Max(0m, (paymentFee - appliedFeeDisc) / paymentFee) : 0m;
                paymentFee = currencyService.Round(Math.Max(0m, paymentFee - appliedFeeDisc), currencyCode);
                paymentFeeTax = currencyService.Round(paymentFeeTax * ratio, currencyCode);
            }

            basket.SubTotal = baseResult.SubTotal;
            basket.Discount = baseResult.Discount;
            basket.AdjustedSubTotal = baseResult.AdjustedSubTotal;
            basket.Tax = currencyService.Round(providerBaseTax + paymentFeeTax, currencyCode);
            basket.Shipping = baseResult.Shipping;
            basket.TaxableShipping = isTaxExempt ? 0m : taxableShippingCost;
            basket.PaymentFee = paymentFee > 0m ? paymentFee : null;
            basket.PaymentFeeTax = paymentFeeTax;
            basket.Total = currencyService.Round(
                basket.AdjustedSubTotal + providerExclusiveTaxToAdd + paymentFeeTax + baseResult.NetShipping + paymentFee,
                currencyCode);
            basket.EffectiveShippingTaxRate = !isTaxExempt && effectiveNetTaxableShipping > 0
                ? Math.Round((orchestrationResult.ProviderResult.ShippingTax / effectiveNetTaxableShipping) * 100m, 4)
                : null;
            basket.IsTaxEstimated = orchestrationResult.ProviderResult.IsEstimated;
            basket.TaxEstimationReason = orchestrationResult.ProviderResult.IsEstimated
                ? orchestrationResult.ProviderResult.EstimationReason
                : null;
            await ApplyAdjusterPipelineAsync(basket, currencyCode, resolvedCountryCode, stateCode, isTaxExempt, pricesIncludeTax, cancellationToken);
            return;
        }

        var shippingTaxConfiguration = isTaxExempt
            ? ShippingTaxConfigurationResult.NotTaxed()
            : await ResolveShippingTaxConfigurationAsync(
                taxCountryCode,
                taxStateCode,
                cancellationToken);

        var isShippingTaxable = !isTaxExempt && (parameters.IsShippingTaxable
            ?? shippingTaxConfiguration.Mode != ShippingTaxMode.NotTaxed);

        var shippingTaxRate = isTaxExempt
            ? 0m
            : shippingTaxConfiguration.Mode == ShippingTaxMode.FixedRate
                ? shippingTaxConfiguration.Rate
                : null;

        // First calculate pre-fee totals so percentage payment fees compute against the exact payable total
        var preFeeCalcResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = basket.LineItems,
            ShippingAmount = shippingCost,
            TaxableShippingAmount = isTaxExempt ? 0m : taxableShippingCost,
            CurrencyCode = currencyCode,
            IsShippingTaxable = isShippingTaxable,
            ShippingTaxRate = shippingTaxRate,
            IsTaxExempt = isTaxExempt,
            RoundingMode = roundingMode,
            PricesIncludeTax = pricesIncludeTax,
            ShippingPricesIncludeTax = shippingPricesIncludeTax,
            EnableCrossBorderDynamicVat = enableCrossBorderDynamicVat,
            HomeTaxRatesByGroup = homeTaxRatesByGroup
        });

        var preFeeTotal = preFeeCalcResult.Total;

        var computedFee = ComputePaymentFeeAmount(paymentFeeConfig, preFeeTotal, currencyCode);
        var calcResult = preFeeCalcResult;
        var resolvedPaymentFeeTax = 0m;
        if (computedFee > 0m)
        {
            var feeTaxRate = 0m;
            var isFeeTaxable = false;
            if (!isTaxExempt && paymentFeeConfig?.FeeTaxGroupId is { } feeTaxGroupId && feeTaxGroupId != Guid.Empty && taxService != null)
            {
                feeTaxRate = await taxService.GetApplicableRateAsync(feeTaxGroupId, taxCountryCode, taxStateCode, cancellationToken);
                isFeeTaxable = feeTaxRate > 0m;
            }

            calcResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
            {
                LineItems = basket.LineItems,
                ShippingAmount = shippingCost,
                TaxableShippingAmount = isTaxExempt ? 0m : taxableShippingCost,
                CurrencyCode = currencyCode,
                IsShippingTaxable = isShippingTaxable,
                ShippingTaxRate = shippingTaxRate,
                IsTaxExempt = isTaxExempt,
                RoundingMode = roundingMode,
                PaymentFeeAmount = computedFee,
                IsPaymentFeeTaxable = isFeeTaxable,
                PaymentFeeTaxRate = feeTaxRate,
                PricesIncludeTax = pricesIncludeTax,
                ShippingPricesIncludeTax = shippingPricesIncludeTax,
                EnableCrossBorderDynamicVat = enableCrossBorderDynamicVat,
                HomeTaxRatesByGroup = homeTaxRatesByGroup
            });

            if (isFeeTaxable && calcResult.PaymentFee > 0m)
            {
                resolvedPaymentFeeTax = currencyService.Round(calcResult.PaymentFee * (feeTaxRate / 100m), currencyCode);
            }
        }

        basket.SubTotal = calcResult.SubTotal;
        basket.Discount = calcResult.Discount;
        basket.AdjustedSubTotal = calcResult.AdjustedSubTotal;
        basket.Tax = isTaxExempt ? 0m : calcResult.Tax;
        basket.Shipping = calcResult.Shipping;
        basket.TaxableShipping = isTaxExempt ? 0m : taxableShippingCost;
        basket.PaymentFee = calcResult.PaymentFee > 0m ? calcResult.PaymentFee : null;
        basket.PaymentFeeTax = resolvedPaymentFeeTax;
        basket.Total = calcResult.Total;
        basket.EffectiveShippingTaxRate = isTaxExempt ? null : calcResult.EffectiveShippingTaxRate;
        basket.IsTaxEstimated = orchestrationResult.IsEstimated;
        basket.TaxEstimationReason = orchestrationResult.IsEstimated
            ? orchestrationResult.EstimationReason
            : null;
        await ApplyAdjusterPipelineAsync(basket, currencyCode, resolvedCountryCode, stateCode, isTaxExempt, pricesIncludeTax, cancellationToken);
    }

    private async Task ApplyAdjusterPipelineAsync(
        Basket basket,
        string currencyCode,
        string? countryCode,
        string? regionCode,
        bool isTaxExempt,
        bool pricesIncludeTax,
        CancellationToken cancellationToken)
    {
        basket.AppliedPriceAdjustments = [];
        if (priceAdjusterPipeline == null)
        {
            return;
        }

        var priceContext = new PriceAdjusterContext
        {
            Basket = basket,
            CurrencyCode = currencyCode,
            CountryCode = countryCode,
            RegionCode = regionCode,
            SubTotal = basket.SubTotal,
            Shipping = basket.Shipping,
            Tax = basket.Tax,
            PaymentFee = basket.PaymentFee ?? 0m,
            Total = basket.Total
        };

        var priceAdjustments = await priceAdjusterPipeline.ApplyPriceAdjustersAsync(priceContext, cancellationToken);
        if (priceAdjustments.Count > 0)
        {
            basket.AppliedPriceAdjustments.AddRange(priceAdjustments);
            var netPriceDelta = currencyService.Round(priceAdjustments.Sum(a => a.Amount), currencyCode);
            var effectiveDelta = 0m;
            if (netPriceDelta < 0m)
            {
                var credit = Math.Min(Math.Abs(netPriceDelta), basket.AdjustedSubTotal);
                effectiveDelta = -credit;
                basket.Discount = currencyService.Round(basket.Discount + credit, currencyCode);
                basket.AdjustedSubTotal = Math.Max(0m, currencyService.Round(basket.AdjustedSubTotal - credit, currencyCode));
            }
            else if (netPriceDelta > 0m)
            {
                effectiveDelta = netPriceDelta;
                basket.AdjustedSubTotal = currencyService.Round(basket.AdjustedSubTotal + netPriceDelta, currencyCode);
            }

            if (effectiveDelta != 0m)
            {
                // Recalculate tax impact of pre-tax price adjustment using basket's weighted product tax rate
                decimal taxDelta = 0m;
                if (!isTaxExempt)
                {
                    var taxableLines = basket.LineItems
                        .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon &&
                                     li.IsTaxable && li.TaxRate > 0m)
                        .ToList();
                    var totalProductValue = basket.LineItems
                        .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
                        .Sum(li => Math.Max(0m, li.Amount * li.Quantity));

                    if (taxableLines.Count > 0 && totalProductValue > 0m)
                    {
                        var weightedRate = taxableLines.Sum(li => Math.Max(0m, li.Amount * li.Quantity) * li.TaxRate) / totalProductValue;
                        if (weightedRate > 0m)
                        {
                            taxDelta = pricesIncludeTax
                                ? currencyService.Round(effectiveDelta - (effectiveDelta / (1m + (weightedRate / 100m))), currencyCode)
                                : currencyService.Round(effectiveDelta * (weightedRate / 100m), currencyCode);
                        }
                    }
                }

                basket.Tax = Math.Max(0m, currencyService.Round(basket.Tax + taxDelta, currencyCode));
                var totalDelta = pricesIncludeTax ? effectiveDelta : (effectiveDelta + taxDelta);
                basket.Total = Math.Max(0m, currencyService.Round(basket.Total + totalDelta, currencyCode));
            }
        }

        var amountContext = new PriceAdjusterContext
        {
            Basket = basket,
            CurrencyCode = currencyCode,
            CountryCode = countryCode,
            RegionCode = regionCode,
            SubTotal = basket.SubTotal,
            Shipping = basket.Shipping,
            Tax = basket.Tax,
            PaymentFee = basket.PaymentFee ?? 0m,
            Total = basket.Total
        };

        var amountAdjustments = await priceAdjusterPipeline.ApplyAmountAdjustersAsync(amountContext, cancellationToken);
        if (amountAdjustments.Count > 0)
        {
            basket.AppliedPriceAdjustments.AddRange(amountAdjustments);
            var netAmountDelta = currencyService.Round(amountAdjustments.Sum(a => a.Amount), currencyCode);
            basket.Total = Math.Max(0m, currencyService.Round(basket.Total + netAmountDelta, currencyCode));
        }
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
        var protectedData = basket.GetProtectedExtendedData();
        if (protectedData.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var rawExempt) &&
            bool.TryParse(rawExempt, out var parsedExempt) &&
            parsedExempt)
        {
            return (true, null);
        }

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

    private async Task<MerchelloStoreRuntimeSettings?> GetEffectiveRuntimeSettingsAsync(CancellationToken ct)
    {
        if (storeSettingsService == null)
        {
            return null;
        }

        return await storeSettingsService.GetRuntimeSettingsAsync(ct);
    }

    private async Task<MerchelloSettings> GetEffectiveSettingsAsync(CancellationToken ct)
    {
        var runtime = await GetEffectiveRuntimeSettingsAsync(ct);
        return runtime?.Merchello ?? _settings;
    }

    private async Task<Address?> ResolveOriginTaxAddressAsync(
        Guid? defaultWarehouseId,
        MerchelloSettings effectiveSettings,
        CancellationToken ct)
    {
        if (warehouseService != null)
        {
            if (defaultWarehouseId.HasValue && defaultWarehouseId.Value != Guid.Empty)
            {
                var defaultWarehouse = await warehouseService.GetWarehouseByIdAsync(defaultWarehouseId.Value, ct);
                if (!string.IsNullOrWhiteSpace(defaultWarehouse?.Address?.CountryCode))
                {
                    return defaultWarehouse.Address;
                }
            }

            var warehouses = await warehouseService.GetWarehouses(ct);
            var firstWithCountry = warehouses.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.Address?.CountryCode));
            if (firstWithCountry != null)
            {
                return firstWithCountry.Address;
            }
        }

        if (!string.IsNullOrWhiteSpace(effectiveSettings.DefaultShippingCountry))
        {
            return new Address { CountryCode = effectiveSettings.DefaultShippingCountry };
        }

        return null;
    }

    private async Task<PaymentMethodSetting?> ResolvePaymentMethodFeeConfigAsync(
        string? providerAlias,
        string? methodAlias,
        CancellationToken ct)
    {
        if (paymentProviderManager == null || string.IsNullOrWhiteSpace(providerAlias))
        {
            return null;
        }

        var provider = await paymentProviderManager.GetProviderAsync(providerAlias.Trim(), requireEnabled: true, ct);
        if (provider?.Setting == null)
        {
            return null;
        }

        var effectiveMethodAlias = string.IsNullOrWhiteSpace(methodAlias)
            ? provider.Provider.GetAvailablePaymentMethods().FirstOrDefault()?.Alias
            : methodAlias.Trim();
        if (string.IsNullOrWhiteSpace(effectiveMethodAlias))
        {
            return null;
        }

        var setting = provider.Setting.MethodSettings.FirstOrDefault(ms =>
            ms.IsEnabled &&
            string.Equals(ms.MethodAlias, effectiveMethodAlias, StringComparison.OrdinalIgnoreCase));

        return setting is { FeeType: not PaymentFeeType.None, FeeAmount: > 0m } ? setting : null;
    }

    private decimal ComputePaymentFeeAmount(
        PaymentMethodSetting? feeConfig,
        decimal preFeePayableTotal,
        string currencyCode)
    {
        if (feeConfig == null || feeConfig.FeeType == PaymentFeeType.None || !feeConfig.FeeAmount.HasValue || feeConfig.FeeAmount.Value <= 0m)
        {
            return 0m;
        }

        if (preFeePayableTotal <= 0m)
        {
            return 0m;
        }

        return feeConfig.FeeType switch
        {
            PaymentFeeType.FixedAmount => currencyService.Round(feeConfig.FeeAmount.Value, currencyCode),
            PaymentFeeType.Percentage => currencyService.Round(preFeePayableTotal * (feeConfig.FeeAmount.Value / 100m), currencyCode),
            _ => 0m
        };
    }

    private async Task<(decimal PaymentFee, decimal PaymentFeeTax)> CalculatePaymentFeeAndTaxAsync(
        PaymentMethodSetting? feeConfig,
        decimal preFeePayableTotal,
        bool isTaxExempt,
        string taxCountryCode,
        string? taxStateCode,
        string currencyCode,
        CancellationToken ct)
    {
        var paymentFee = ComputePaymentFeeAmount(feeConfig, preFeePayableTotal, currencyCode);
        if (paymentFee <= 0m)
        {
            return (0m, 0m);
        }

        if (isTaxExempt || feeConfig?.FeeTaxGroupId is not { } taxGroupId || taxGroupId == Guid.Empty || taxService == null)
        {
            return (paymentFee, 0m);
        }

        var feeTaxRate = await taxService.GetApplicableRateAsync(taxGroupId, taxCountryCode, taxStateCode, ct);
        var feeTax = feeTaxRate > 0m
            ? currencyService.Round(paymentFee * (feeTaxRate / 100m), currencyCode)
            : 0m;

        return (paymentFee, feeTax);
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
