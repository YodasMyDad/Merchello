using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Works out the amounts of a basket in the currency of the shopper, line by line and rounded as
/// <see cref="InvoiceService.CreateOrderFromBasketAsync"/> does. Everybody who shows or charges an amount before there is an
/// invoice asks this service, so the shopper pays what they were shown.
/// </summary>
public class PresentmentTotalsService(
    ICurrencyService currencyService,
    AddressFactory addressFactory,
    IOptions<MerchelloSettings> settings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ILineItemService? lineItemService = null,
    ITaxProviderManager? taxProviderManager = null,
    ITaxService? taxService = null,
    ITaxOrchestrationService? taxOrchestrationService = null,
    IWarehouseService? warehouseService = null,
    ICustomerService? customerService = null) : IPresentmentTotalsService
{
    /// <inheritdoc />
    public async Task<PresentmentTotals> CalculateAsync(PresentmentTotalsParameters parameters, CancellationToken cancellationToken = default)
    {
        var basket = parameters.Basket;
        var shippingStore = parameters.ShippingAmount;
        var taxableShippingStore = parameters.TaxableShippingAmount;
        var shippingCountryCode = parameters.ShippingCountryCode;
        var shippingRegionCode = parameters.ShippingRegionCode;
        var presentmentCurrency = parameters.PresentmentCurrency;
        var storeCurrency = parameters.StoreCurrency;
        var pricingRate = parameters.PricingRate;
        var orderShipping = parameters.OrderShipping;

        if (QuotedBasket.GetTerms(basket) is { Payable: { } payable } quote &&
            string.Equals(quote.CurrencyCode, presentmentCurrency, StringComparison.OrdinalIgnoreCase))
        {
            // Every caller has just calculated the basket, a quote to the penny as its invoice
            return new PresentmentTotals(
                payable.SubTotal,
                payable.Discount,
                payable.Shipping,
                quote.ShippingPricesIncludeTax && payable.ShippingTaxRate is > 0m and var rate
                    ? currencyService.Round(payable.Shipping / (1m + (rate / 100m)), presentmentCurrency)
                    : payable.Shipping,
                ShippingDiscount: 0m,
                payable.Tax,
                payable.Total);
        }

        if (QuotedBasket.GetShippingAmount(basket) is { } quotedShipping)
        {
            shippingStore = quotedShipping;
            taxableShippingStore = quotedShipping;
            orderShipping = null;
        }

        // The basket was just calculated in the shopper's currency too, with price adjusters and the answer of the tax provider
        var adjustmentAfterTax = basket.ResolveAdjustmentsAfterTax();
        if (pricingRate is > 0m && GetStoreShipping(basket).Shipping == shippingStore &&
            OrderCurrencyTotals.InOrderCurrency(basket, presentmentCurrency, pricingRate.Value, currencyService) is { } calculated)
        {
            adjustmentAfterTax = currencyService.ConvertToPresentmentCurrency(adjustmentAfterTax, pricingRate.Value, presentmentCurrency);
            basket = calculated;
            storeCurrency = presentmentCurrency;
        }

        if (string.Equals(presentmentCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase) ||
            pricingRate is null or <= 0m)
        {
            var rawShippingDiscount = basket.LineItems
                .Where(li => li.LineItemType == LineItemType.Discount && li.IsShippingDiscount())
                .Sum(li => Math.Abs(li.Amount));
            var sameCurrencyShippingDiscount = basket.Shipping > 0m && rawShippingDiscount > 0m
                ? currencyService.Round(Math.Min(rawShippingDiscount, basket.Shipping), presentmentCurrency)
                : 0m;
            var sameCurrencyNetShipping = sameCurrencyShippingDiscount > 0m
                ? Math.Max(0m, currencyService.Round(basket.Shipping - sameCurrencyShippingDiscount, presentmentCurrency))
                : basket.Shipping;
            var sameCurrencyNetShippingExTax = sameCurrencyNetShipping;

            var sameCurrencySettings = (storeSettingsService != null
                ? (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken))?.Merchello
                : null) ?? settings.Value;
            var sameCurrencyShippingPricesIncludeTax =
                InvoiceTaxShippingHelper.ResolveBasketShippingPricesIncludeTax(basket, sameCurrencySettings);
            if (sameCurrencyShippingPricesIncludeTax &&
                !BasketTaxExemption.IsExempt(basket) &&
                sameCurrencyNetShipping > 0m)
            {
                decimal? shipRate = basket.EffectiveShippingTaxRate;
                if ((!shipRate.HasValue || shipRate.Value <= 0m) &&
                    taxProviderManager != null &&
                    !string.IsNullOrWhiteSpace(shippingCountryCode))
                {
                    var shipTaxCfg = await taxProviderManager.GetShippingTaxConfigurationAsync(
                        shippingCountryCode,
                        shippingRegionCode,
                        cancellationToken);
                    if (shipTaxCfg is { Mode: ShippingTaxMode.FixedRate, Rate: > 0m })
                    {
                        shipRate = shipTaxCfg.Rate;
                    }
                }

                if (shipRate is > 0m)
                {
                    sameCurrencyNetShippingExTax = currencyService.Round(
                        sameCurrencyNetShipping / (1m + (shipRate.Value / 100m)),
                        presentmentCurrency);
                }
            }

            return new PresentmentTotals(
                basket.SubTotal,
                basket.Discount,
                basket.Shipping,
                sameCurrencyNetShippingExTax,
                sameCurrencyShippingDiscount,
                basket.Tax,
                basket.Total,
                adjustmentAfterTax);
        }

        if (lineItemService == null)
        {
            var fallbackSubTotal = currencyService.ConvertToPresentmentCurrency(basket.SubTotal, pricingRate.Value, presentmentCurrency);
            var fallbackDiscount = currencyService.ConvertToPresentmentCurrency(basket.Discount, pricingRate.Value, presentmentCurrency);
            var fallbackShipping = currencyService.ConvertToPresentmentCurrency(basket.Shipping, pricingRate.Value, presentmentCurrency);
            var fallbackTax = currencyService.ConvertToPresentmentCurrency(basket.Tax, pricingRate.Value, presentmentCurrency);
            var fallbackTotal = currencyService.Round(
                Math.Max(0m, fallbackSubTotal - fallbackDiscount) + fallbackShipping + fallbackTax,
                presentmentCurrency);
            return new PresentmentTotals(
                fallbackSubTotal,
                fallbackDiscount,
                fallbackShipping,
                fallbackShipping,
                0m,
                fallbackTax,
                fallbackTotal);
        }

        var runtimeSettings = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)
            : null;
        var effectiveSettings = runtimeSettings?.Merchello ?? settings.Value;
        var roundingMode = effectiveSettings.OrderRoundingMode;
        var pricesIncludeTax = basket.GetPricesIncludeTax(effectiveSettings.PricesIncludeTax);
        var shippingPricesIncludeTax = InvoiceTaxShippingHelper.ResolveBasketShippingPricesIncludeTax(basket, effectiveSettings);
        // Without an address the lines have the tax of the default country, as in the basket
        var enableCrossBorderDynamicVat = effectiveSettings.ReplacesHomeTax(
            !string.IsNullOrWhiteSpace(shippingCountryCode) ? shippingCountryCode : effectiveSettings.DefaultShippingCountry);
        var (isTaxExempt, taxExemptionNumber) = parameters.IsTaxExempt is { } isExempt
            ? (isExempt, parameters.TaxExemptionNumber)
            : await CustomerTaxExemption.ResolveAsync(basket, customerService, storeSettingsService, cancellationToken);

        var convertedItems = OrderCurrencyTotals.ConvertLines(basket.LineItems, pricingRate.Value, presentmentCurrency, currencyService);
        var presentmentShipping = currencyService.ConvertToPresentmentCurrency(shippingStore, pricingRate.Value, presentmentCurrency);
        var presentmentTaxableShipping = currencyService.ConvertToPresentmentCurrency(taxableShippingStore, pricingRate.Value, presentmentCurrency);
        if (orderShipping is { Count: > 1 })
        {
            // The invoice converts the delivery of each order, so the sum can be a cent more or less
            var converted = orderShipping
                .Select(x => (Cost: currencyService.ConvertToPresentmentCurrency(x.Cost, pricingRate.Value, presentmentCurrency), x.IsTaxable))
                .ToList();
            presentmentShipping = converted.Sum(x => x.Cost);
            presentmentTaxableShipping = converted.Where(x => x.IsTaxable).Sum(x => x.Cost);
        }

        var hasPaymentFeeLines = convertedItems.Any(li => li.LineItemType == LineItemType.PaymentFee);
        decimal? explicitPaymentFee = !hasPaymentFeeLines && basket.PaymentFee is > 0m
            ? currencyService.ConvertToPresentmentCurrency(basket.PaymentFee.Value, pricingRate.Value, presentmentCurrency)
            : null;

        Dictionary<Guid, decimal>? homeTaxRatesByGroup = null;
        decimal? homeTaxRate = null;
        if (pricesIncludeTax || shippingPricesIncludeTax)
        {
            var homeCountry = !string.IsNullOrWhiteSpace(effectiveSettings.HomeTaxCountryCode)
                ? effectiveSettings.HomeTaxCountryCode
                : (effectiveSettings.DefaultShippingCountry ?? Constants.FallbackCountryCode);

            if (taxService != null)
            {
                homeTaxRatesByGroup = new Dictionary<Guid, decimal>();
                foreach (var groupId in convertedItems
                             .Where(li => li.TaxGroupId.HasValue && li.TaxGroupId.Value != Guid.Empty)
                             .Select(li => li.TaxGroupId!.Value)
                             .Distinct())
                {
                    homeTaxRatesByGroup[groupId] = await taxService.GetApplicableRateAsync(groupId, homeCountry, null, cancellationToken);
                }
            }

            if (shippingPricesIncludeTax && taxProviderManager != null)
            {
                var homeShipConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(homeCountry, null, cancellationToken);
                // Stays null when the delivery has the tax of the goods, so that it is worked out as for the invoice
                homeTaxRate = HomeShippingTaxRateHelper.ResolveHomeShippingTaxRate(homeShipConfig);
            }
        }

        var originTaxAddress = await ResolveOriginTaxAddressAsync(runtimeSettings?.DefaultWarehouseId, effectiveSettings, cancellationToken);
        var effectiveTaxCountryCode = shippingCountryCode;
        var effectiveTaxRegionCode = shippingRegionCode;
        if (effectiveSettings.TaxCalculationSource == TaxCalculationSource.Origin &&
            !string.IsNullOrWhiteSpace(originTaxAddress?.CountryCode))
        {
            effectiveTaxCountryCode = originTaxAddress.CountryCode;
            effectiveTaxRegionCode = originTaxAddress.CountyState?.RegionCode;
        }

        if (taxOrchestrationService != null)
        {
            var taxableLineItems = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
                convertedItems,
                currencyService,
                presentmentCurrency,
                pricesIncludeTax,
                roundingMode);
            var netTaxableShippingForProvider = LineItemTaxCalculationExtensions.CalculateNetTaxableShipping(
                convertedItems,
                presentmentShipping,
                presentmentTaxableShipping,
                currencyService,
                presentmentCurrency);
            var effectiveNetTaxableShipping = isTaxExempt ? 0m : netTaxableShippingForProvider;

            var stripHomeVatForExternalProvider = (enableCrossBorderDynamicVat || isTaxExempt) &&
                                                  (pricesIncludeTax || shippingPricesIncludeTax);
            var providerLineItems = stripHomeVatForExternalProvider && pricesIncludeTax
                ? StripEmbeddedHomeVatFromTaxableLineItems(taxableLineItems, homeTaxRatesByGroup, homeTaxRate, presentmentCurrency)
                : taxableLineItems;
            var effectiveHomeShippingRate = ResolveEffectiveHomeShippingRate(
                convertedItems, homeTaxRatesByGroup, homeTaxRate, pricesIncludeTax);
            var providerShippingBase = isTaxExempt && shippingPricesIncludeTax
                ? netTaxableShippingForProvider
                : effectiveNetTaxableShipping;
            var providerShippingAmount = stripHomeVatForExternalProvider &&
                                         shippingPricesIncludeTax &&
                                         effectiveHomeShippingRate > 0m &&
                                         providerShippingBase > 0m
                ? currencyService.Round(providerShippingBase / (1m + (effectiveHomeShippingRate / 100m)), presentmentCurrency)
                : providerShippingBase;

            var orchestrationShippingAddress = !string.IsNullOrWhiteSpace(shippingCountryCode)
                ? addressFactory.CreateAddress(
                    name: basket.ShippingAddress?.Name ?? string.Empty,
                    addressOne: basket.ShippingAddress?.AddressOne ?? string.Empty,
                    addressTwo: basket.ShippingAddress?.AddressTwo,
                    townCity: basket.ShippingAddress?.TownCity ?? string.Empty,
                    postalCode: basket.ShippingAddress?.PostalCode ?? string.Empty,
                    countryCode: shippingCountryCode,
                    countyState: shippingRegionCode,
                    regionCode: shippingRegionCode,
                    phone: basket.ShippingAddress?.Phone,
                    email: basket.BillingAddress?.Email)
                : basket.ShippingAddress ?? addressFactory.CreateCountryOnly(effectiveSettings.DefaultShippingCountry ?? Constants.FallbackCountryCode);

            var orchestrationResult = await taxOrchestrationService.CalculateAsync(
                new TaxOrchestrationRequest
                {
                    ShippingAddress = orchestrationShippingAddress,
                    BillingAddress = basket.BillingAddress,
                    OriginAddress = originTaxAddress,
                    TaxCalculationSource = effectiveSettings.TaxCalculationSource,
                    CurrencyCode = presentmentCurrency,
                    LineItems = providerLineItems,
                    RebuildLineItems = isTaxExempt || !convertedItems.HasMixedTaxBasis(pricesIncludeTax)
                        ? null
                        : lineResults =>
                        {
                            ApplyProviderLineResultsToLineItems(convertedItems, lineResults);
                            var rebuilt = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(convertedItems, currencyService, presentmentCurrency, pricesIncludeTax, roundingMode);
                            return stripHomeVatForExternalProvider && pricesIncludeTax
                                ? StripEmbeddedHomeVatFromTaxableLineItems(rebuilt, homeTaxRatesByGroup, homeTaxRate, presentmentCurrency)
                                : rebuilt;
                        },
                    ShippingAmount = providerShippingAmount,
                    CustomerId = basket.CustomerId,
                    CustomerEmail = basket.BillingAddress?.Email,
                    IsTaxExempt = isTaxExempt,
                    TaxExemptionNumber = taxExemptionNumber,
                    TransactionDate = DateTime.UtcNow,
                    AllowEstimate = true,
                    PricesIncludeTax = pricesIncludeTax && !stripHomeVatForExternalProvider,
                    ShippingPricesIncludeTax = shippingPricesIncludeTax && !stripHomeVatForExternalProvider,
                    HomeTaxRate = homeTaxRate,
                    HomeTaxRatesByGroup = homeTaxRatesByGroup
                },
                cancellationToken);

            if (orchestrationResult.Success &&
                !orchestrationResult.UseCentralizedCalculation &&
                orchestrationResult.ProviderResult != null)
            {
                // An exempt buyer's lines keep our own rates: prices with and without tax are compared with them.
                if (!isTaxExempt || !convertedItems.HasMixedTaxBasis(pricesIncludeTax))
                {
                    ApplyProviderLineResultsToLineItems(convertedItems, orchestrationResult.ProviderResult.LineResults);
                }

                var baseResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
                {
                    LineItems = convertedItems,
                    ProviderTaxByLineItemId = isTaxExempt
                        ? null
                        : ProviderLineTaxes.ByLineItemId(convertedItems, orchestrationResult.ProviderResult.LineResults),
                    ShippingAmount = presentmentShipping,
                    TaxableShippingAmount = isTaxExempt && !shippingPricesIncludeTax ? 0m : presentmentTaxableShipping,
                    CurrencyCode = presentmentCurrency,
                    IsShippingTaxable = false,
                    ShippingTaxRate = 0m,
                    IsTaxExempt = isTaxExempt,
                    RoundingMode = roundingMode,
                    PaymentFeeAmount = explicitPaymentFee,
                    PricesIncludeTax = pricesIncludeTax,
                    ShippingPricesIncludeTax = shippingPricesIncludeTax,
                    EnableCrossBorderDynamicVat = false,
                    HomeTaxRate = homeTaxRate,
                    HomeTaxRatesByGroup = homeTaxRatesByGroup
                });

                var providerTotalTax = isTaxExempt ? 0m : currencyService.Round(orchestrationResult.ProviderResult.TotalTax, presentmentCurrency);
                var providerShippingTax = isTaxExempt ? 0m : currencyService.Round(orchestrationResult.ProviderResult.ShippingTax, presentmentCurrency);
                var providerLineTax = Math.Max(0m, currencyService.Round(providerTotalTax - providerShippingTax, presentmentCurrency));

                var effectiveAdjustedSubTotal = baseResult.AdjustedSubTotal;
                var effectiveNetShipping = baseResult.NetShipping;
                decimal providerExclusiveTaxToAdd;

                if (!isTaxExempt && stripHomeVatForExternalProvider)
                {
                    var strippedBaseResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
                    {
                        LineItems = convertedItems,
                        ShippingAmount = presentmentShipping,
                        TaxableShippingAmount = presentmentTaxableShipping,
                        CurrencyCode = presentmentCurrency,
                        IsShippingTaxable = false,
                        ShippingTaxRate = 0m,
                        IsTaxExempt = true,
                        RoundingMode = roundingMode,
                        PaymentFeeAmount = explicitPaymentFee,
                        PricesIncludeTax = pricesIncludeTax,
                        ShippingPricesIncludeTax = shippingPricesIncludeTax,
                        EnableCrossBorderDynamicVat = false,
                        HomeTaxRate = homeTaxRate,
                        HomeTaxRatesByGroup = homeTaxRatesByGroup
                    });

                    if (pricesIncludeTax)
                    {
                        effectiveAdjustedSubTotal = currencyService.Round(strippedBaseResult.AdjustedSubTotal + providerLineTax, presentmentCurrency);
                    }

                    if (shippingPricesIncludeTax)
                    {
                        effectiveNetShipping = currencyService.Round(Math.Max(0m, strippedBaseResult.NetShipping + providerShippingTax), presentmentCurrency);
                    }

                    providerExclusiveTaxToAdd =
                        (pricesIncludeTax ? 0m : providerLineTax) +
                        (shippingPricesIncludeTax ? 0m : providerShippingTax);
                }
                else
                {
                    providerExclusiveTaxToAdd = pricesIncludeTax
                        ? (shippingPricesIncludeTax ? 0m : providerShippingTax)
                        : (shippingPricesIncludeTax ? providerLineTax : providerTotalTax);
                }

                decimal paymentFeeTax = 0m;
                if (!isTaxExempt && baseResult.PaymentFee > 0m)
                {
                    var feeLines = convertedItems.Where(li => li.LineItemType == LineItemType.PaymentFee && li.IsTaxable && li.TaxRate > 0m).ToList();
                    if (feeLines.Count > 0)
                    {
                        var grossFeeTotal = convertedItems
                            .Where(li => li.LineItemType == LineItemType.PaymentFee)
                            .Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity)));
                        if (grossFeeTotal > 0m)
                        {
                            var weightedFeeRate = feeLines.Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity)) * li.TaxRate) / grossFeeTotal;
                            paymentFeeTax = currencyService.Round(baseResult.PaymentFee * (weightedFeeRate / 100m), presentmentCurrency);
                        }
                    }
                }

                var combinedTax = isTaxExempt ? 0m : currencyService.Round(providerTotalTax + paymentFeeTax, presentmentCurrency);
                var combinedTotal = currencyService.Round(
                    effectiveAdjustedSubTotal + providerExclusiveTaxToAdd + paymentFeeTax + effectiveNetShipping + baseResult.PaymentFee,
                    presentmentCurrency);
                var providerNetShippingExTax = shippingPricesIncludeTax && !isTaxExempt
                    ? Math.Max(0m, currencyService.Round(effectiveNetShipping - providerShippingTax, presentmentCurrency))
                    : effectiveNetShipping;

                return new PresentmentTotals(
                    baseResult.SubTotal,
                    baseResult.Discount,
                    baseResult.Shipping,
                    providerNetShippingExTax,
                    baseResult.ShippingDiscount,
                    combinedTax,
                    combinedTotal);
            }
        }

        var isShippingTaxable = false;
        decimal? shippingTaxRate = basket.EffectiveShippingTaxRate;
        if (!isTaxExempt && !string.IsNullOrWhiteSpace(effectiveTaxCountryCode) && presentmentTaxableShipping > 0m)
        {
            if (taxProviderManager != null)
            {
                var shipTaxConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(
                    effectiveTaxCountryCode,
                    effectiveTaxRegionCode,
                    cancellationToken) ?? ShippingTaxConfigurationResult.NotTaxed();
                isShippingTaxable = shipTaxConfig.Mode != ShippingTaxMode.NotTaxed;
                shippingTaxRate = shipTaxConfig.Mode == ShippingTaxMode.FixedRate
                    ? shipTaxConfig.Rate
                    : null;
            }
            else if (basket.EffectiveShippingTaxRate is > 0m)
            {
                isShippingTaxable = true;
            }
        }

        var calc = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = convertedItems,
            ShippingAmount = presentmentShipping,
            TaxableShippingAmount = isTaxExempt && !shippingPricesIncludeTax ? 0m : presentmentTaxableShipping,
            CurrencyCode = presentmentCurrency,
            IsShippingTaxable = !isTaxExempt && isShippingTaxable,
            ShippingTaxRate = isTaxExempt ? 0m : shippingTaxRate,
            IsTaxExempt = isTaxExempt,
            RoundingMode = roundingMode,
            PaymentFeeAmount = explicitPaymentFee,
            PricesIncludeTax = pricesIncludeTax,
            ShippingPricesIncludeTax = shippingPricesIncludeTax,
            EnableCrossBorderDynamicVat = enableCrossBorderDynamicVat,
            HomeTaxRate = homeTaxRate,
            HomeTaxRatesByGroup = homeTaxRatesByGroup
        });

        var calcNetShippingExTax = calc.NetShipping;
        if (shippingPricesIncludeTax && !isTaxExempt && isShippingTaxable && calc.NetShipping > 0m)
        {
            var effectiveShipRate = shippingTaxRate ?? calc.EffectiveShippingTaxRate ?? 0m;
            if (effectiveShipRate > 0m)
            {
                calcNetShippingExTax = currencyService.Round(
                    calc.NetShipping / (1m + (effectiveShipRate / 100m)),
                    presentmentCurrency);
            }
        }

        return new PresentmentTotals(
            calc.SubTotal,
            calc.Discount,
            calc.Shipping,
            calcNetShippingExTax,
            calc.ShippingDiscount,
            isTaxExempt ? 0m : calc.Tax,
            calc.Total);
    }

    /// <summary>
    /// The delivery before tax was taken out of it for this buyer, which is where an invoice starts from.
    /// </summary>
    internal static (decimal Shipping, decimal TaxableShipping) GetStoreShipping(Basket basket)
    {
        var protectedData = basket.GetProtectedExtendedData();
        var shipping = Read(Constants.ExtendedDataKeys.RawQuotedShippingAmount) is { } raw ? Math.Max(0m, raw) : basket.Shipping;
        var taxable = Read(Constants.ExtendedDataKeys.RawQuotedTaxableShippingAmount) ?? basket.TaxableShipping ?? shipping;
        return (shipping, Math.Clamp(taxable, 0m, shipping));

        decimal? Read(string key) =>
            protectedData.TryGetValue(key, out var value) &&
            decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount)
                ? amount
                : null;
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
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.PaymentFee)
            .ToList();

        var byId = taxableLineItems.ToDictionary(li => li.Id);
        var bySku = taxableLineItems
            .Where(li => !string.IsNullOrWhiteSpace(li.Sku))
            .GroupBy(li => li.Sku!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new Queue<LineItem>(g), StringComparer.OrdinalIgnoreCase);

        foreach (var lineResult in lineResults)
        {
            LineItem? lineItem = null;

            if (lineResult.LineItemId.HasValue && byId.TryGetValue(lineResult.LineItemId.Value, out var idMatch))
            {
                lineItem = idMatch;
            }
            else if (!string.IsNullOrWhiteSpace(lineResult.Sku)
                     && bySku.TryGetValue(lineResult.Sku, out var skuMatches)
                     && skuMatches.Count > 0)
            {
                lineItem = skuMatches.Dequeue();
            }

            if (lineItem == null)
            {
                continue;
            }

            lineItem.TaxRate = lineResult.TaxRate;
            lineItem.IsTaxable = lineResult.IsTaxable;
        }
    }

    private async Task<Address?> ResolveOriginTaxAddressAsync(
        Guid? defaultWarehouseId,
        MerchelloSettings effectiveSettings,
        CancellationToken cancellationToken)
    {
        if (warehouseService != null)
        {
            if (defaultWarehouseId.HasValue && defaultWarehouseId.Value != Guid.Empty)
            {
                var defaultWarehouse = await warehouseService.GetWarehouseByIdAsync(defaultWarehouseId.Value, cancellationToken);
                if (!string.IsNullOrWhiteSpace(defaultWarehouse?.Address?.CountryCode))
                {
                    return defaultWarehouse.Address;
                }
            }

            var warehouses = await warehouseService.GetWarehouses(cancellationToken);
            var firstWithCountry = warehouses.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.Address?.CountryCode));
            if (firstWithCountry != null)
            {
                return firstWithCountry.Address;
            }
        }

        if (!string.IsNullOrWhiteSpace(effectiveSettings.DefaultShippingCountry))
        {
            return addressFactory.CreateCountryOnly(effectiveSettings.DefaultShippingCountry);
        }

        return null;
    }

    private List<TaxableLineItem> StripEmbeddedHomeVatFromTaxableLineItems(
        List<TaxableLineItem> items,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup,
        decimal? homeTaxRate,
        string currencyCode)
    {
        var stripped = new List<TaxableLineItem>(items.Count);
        foreach (var item in items)
        {
            var unitAmount = item.Amount;
            if (item.IsTaxable && item.PricesIncludeTax != false && unitAmount > 0m)
            {
                decimal? rate = null;
                if (item.TaxGroupId.HasValue &&
                    homeTaxRatesByGroup != null &&
                    homeTaxRatesByGroup.TryGetValue(item.TaxGroupId.Value, out var groupRate))
                {
                    rate = groupRate;
                }
                else if (homeTaxRate is > 0m)
                {
                    rate = homeTaxRate.Value;
                }

                if (rate is > 0m)
                {
                    unitAmount = currencyService.Round(unitAmount / (1m + (rate.Value / 100m)), currencyCode);
                }
            }

            stripped.Add(new TaxableLineItem
            {
                LineItemId = item.LineItemId,
                Sku = item.Sku,
                Name = item.Name,
                Amount = unitAmount,
                Quantity = item.Quantity,
                TaxGroupId = item.TaxGroupId,
                TaxCode = item.TaxCode,
                IsTaxable = item.IsTaxable,
                PricesIncludeTax = false
            });
        }

        return stripped;
    }

    private static decimal ResolveEffectiveHomeShippingRate(
        List<LineItem> lineItems,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup,
        decimal? homeTaxRate,
        bool pricesIncludeTax)
    {
        if (homeTaxRate.HasValue)
        {
            return Math.Max(0m, homeTaxRate.Value);
        }

        if (homeTaxRatesByGroup == null || homeTaxRatesByGroup.Count == 0)
        {
            return 0m;
        }

        var sellable = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();
        var totalWeight = 0m;
        var weightedRateSum = 0m;
        foreach (var li in sellable)
        {
            var lineTotal = Math.Max(0m, li.Amount * li.Quantity);
            var rate = li.IsTaxable && li.TaxGroupId.HasValue && homeTaxRatesByGroup.TryGetValue(li.TaxGroupId.Value, out var groupRate)
                ? Math.Max(0m, groupRate)
                : 0m;
            var weight = li.GetPricesIncludeTax(pricesIncludeTax) && rate > 0m
                ? lineTotal / (1m + (rate / 100m))
                : lineTotal;
            totalWeight += weight;
            weightedRateSum += weight * rate;
        }

        return totalWeight > 0m ? weightedRateSum / totalWeight : 0m;
    }
}
