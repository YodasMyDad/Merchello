using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Shipping.Services;

/// <summary>
/// Single source of truth for deriving warehouse/basket shipping-group metrics
/// (weight, net subtotal, tax, and item quantity) across DefaultOrderGroupingStrategy,
/// ShippingService, ShippingQuoteService, and InvoiceService.
/// </summary>
internal static class ShippingGroupMetricsHelper
{
    public static bool IsTaxExemptBasket(Basket basket) =>
        basket.IsTaxExempt ||
        (basket.GetProtectedExtendedData().TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var exemptVal) &&
         bool.TryParse(exemptVal, out var parsedExempt) && parsedExempt);

    public static async Task<Dictionary<Guid, decimal>?> ResolveHomeTaxRatesByGroupAsync(
        Basket basket,
        MerchelloSettings? effectiveSettings,
        ITaxService? taxService,
        CancellationToken cancellationToken = default)
    {
        if (!basket.PricesIncludeTax || taxService == null)
        {
            return null;
        }

        var isTaxExemptBasket = IsTaxExemptBasket(basket);
        var enableCrossBorderDynamicVat = effectiveSettings?.EnableCrossBorderDynamicVat == true;
        if (!isTaxExemptBasket && !enableCrossBorderDynamicVat)
        {
            return null;
        }

        var groupIds = basket.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon &&
                         li.TaxGroupId.HasValue && li.TaxGroupId.Value != Guid.Empty)
            .Select(li => li.TaxGroupId!.Value)
            .Distinct()
            .ToList();

        if (groupIds.Count == 0)
        {
            return null;
        }

        var homeCountry = !string.IsNullOrWhiteSpace(effectiveSettings?.HomeTaxCountryCode)
            ? effectiveSettings.HomeTaxCountryCode
            : (effectiveSettings?.DefaultShippingCountry ?? Constants.FallbackCountryCode);

        var homeRates = new Dictionary<Guid, decimal>(groupIds.Count);
        foreach (var groupId in groupIds)
        {
            homeRates[groupId] = await taxService.GetApplicableRateAsync(groupId, homeCountry, null, cancellationToken);
        }

        return homeRates;
    }

    public static ShippingGroupMetrics ComputeGroupMetrics<TLine>(
        IReadOnlyCollection<TLine> groupLines,
        Func<TLine, Guid> getLineItemId,
        Func<TLine, int> getQuantity,
        Func<TLine, decimal> getAmount,
        Basket basket,
        IReadOnlyDictionary<Guid, LineItem> basketLineItemsById,
        IReadOnlyDictionary<Guid, Product> productsById,
        string storeCurrencyCode,
        ICurrencyService? currencyService,
        bool enableCrossBorderDynamicVat = false,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup = null)
    {
        var isTaxExemptBasket = IsTaxExemptBasket(basket);
        var totalWeightKg = 0m;
        var netSubTotal = 0m;
        var taxAmount = 0m;
        var totalQuantity = 0;

        foreach (var groupLine in groupLines)
        {
            var qty = Math.Max(0, getQuantity(groupLine));
            totalQuantity += qty;

            var lineGross = getAmount(groupLine) * qty;
            basketLineItemsById.TryGetValue(getLineItemId(groupLine), out var basketLine);

            var (lineNet, lineTax) = ComputeLineNetAndTax(
                basketLine,
                lineGross,
                basket.PricesIncludeTax,
                isTaxExemptBasket,
                enableCrossBorderDynamicVat,
                homeTaxRatesByGroup,
                storeCurrencyCode,
                currencyService);
            netSubTotal += lineNet;
            taxAmount += lineTax;

            if (basketLine == null)
            {
                continue;
            }

            if (basketLine.ProductId.HasValue && productsById.TryGetValue(basketLine.ProductId.Value, out var product))
            {
                var packages = product.PackageConfigurations.Count > 0
                    ? product.PackageConfigurations
                    : product.ProductRoot?.DefaultPackageConfigurations ?? [];
                var unitWeight = packages.Sum(p => p.Weight);
                totalWeightKg += unitWeight * qty;
            }

            var splitRatio = basketLine.Quantity > 0
                ? (decimal)qty / basketLine.Quantity
                : 1m;

            foreach (var addon in basket.LineItems.Where(li => li.IsAddonLinkedToParent(basketLine)))
            {
                var effectiveAddonQty = Math.Max(0, addon.Quantity) * splitRatio;
                var addonGross = addon.Amount * effectiveAddonQty;
                var (addonNet, addonTax) = ComputeLineNetAndTax(
                    addon,
                    addonGross,
                    basket.PricesIncludeTax,
                    isTaxExemptBasket,
                    enableCrossBorderDynamicVat,
                    homeTaxRatesByGroup,
                    storeCurrencyCode,
                    currencyService);
                netSubTotal += addonNet;
                taxAmount += addonTax;

                var addonWeight = ReadWeightKg(addon.ExtendedData);
                if (addonWeight > 0m)
                {
                    totalWeightKg += addonWeight * effectiveAddonQty;
                }
            }
        }

        return new ShippingGroupMetrics(
            WeightKg: totalWeightKg,
            NetSubTotal: RoundCurrency(netSubTotal, storeCurrencyCode, currencyService),
            TaxAmount: RoundCurrency(taxAmount, storeCurrencyCode, currencyService),
            Quantity: totalQuantity);
    }

    public static (decimal NetSubTotal, decimal TaxAmount) ComputeBasketLineItemsNetAndTax(
        IEnumerable<LineItem> lineItems,
        Basket basket,
        string storeCurrencyCode,
        ICurrencyService? currencyService,
        bool enableCrossBorderDynamicVat = false,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup = null)
    {
        var isTaxExemptBasket = IsTaxExemptBasket(basket);
        var netSubTotal = 0m;
        var taxAmount = 0m;

        foreach (var item in lineItems)
        {
            var qty = Math.Max(0, item.Quantity);
            var lineGross = item.Amount * qty;
            var (lineNet, lineTax) = ComputeLineNetAndTax(
                item,
                lineGross,
                basket.PricesIncludeTax,
                isTaxExemptBasket,
                enableCrossBorderDynamicVat,
                homeTaxRatesByGroup,
                storeCurrencyCode,
                currencyService);
            netSubTotal += lineNet;
            taxAmount += lineTax;
        }

        return (
            RoundCurrency(netSubTotal, storeCurrencyCode, currencyService),
            RoundCurrency(taxAmount, storeCurrencyCode, currencyService));
    }

    public static decimal CalculateLinkedAddonTotalWeight(
        Basket basket,
        LineItem parentLineItem,
        decimal splitRatio)
    {
        var totalAddonWeight = 0m;
        foreach (var addon in basket.LineItems.Where(li => li.IsAddonLinkedToParent(parentLineItem)))
        {
            var addonWeight = ReadWeightKg(addon.ExtendedData);
            if (addonWeight > 0m)
            {
                totalAddonWeight += addonWeight * Math.Max(0, addon.Quantity) * splitRatio;
            }
        }

        return totalAddonWeight;
    }

    public static decimal ReadWeightKg(Dictionary<string, object>? extendedData)
    {
        if (extendedData == null || !extendedData.TryGetValue(Constants.ExtendedDataKeys.WeightKg, out var weightObj))
        {
            return 0m;
        }

        var unwrapped = weightObj.UnwrapJsonElement();
        if (unwrapped is decimal d)
        {
            return d > 0m ? d : 0m;
        }

        if (unwrapped != null &&
            decimal.TryParse(unwrapped.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) &&
            parsed > 0m)
        {
            return parsed;
        }

        return 0m;
    }

    private static (decimal Net, decimal Tax) ComputeLineNetAndTax(
        LineItem? lineItem,
        decimal rawLineAmount,
        bool pricesIncludeTax,
        bool isTaxExemptBasket,
        bool enableCrossBorderDynamicVat,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup,
        string storeCurrencyCode,
        ICurrencyService? currencyService)
    {
        var roundedGross = RoundCurrency(Math.Max(0m, rawLineAmount), storeCurrencyCode, currencyService);
        if (roundedGross <= 0m || lineItem == null || !lineItem.IsTaxable)
        {
            return (roundedGross, 0m);
        }

        var destRate = Math.Max(0m, lineItem.TaxRate);

        if (!lineItem.GetPricesIncludeTax(pricesIncludeTax))
        {
            var exclusiveTax = !isTaxExemptBasket && destRate > 0m
                ? RoundCurrency(roundedGross * (destRate / 100m), storeCurrencyCode, currencyService)
                : 0m;
            return (roundedGross, exclusiveTax);
        }

        // Gross pricing (PricesIncludeTax == true): back out embedded VAT so ShippingCostResolver
        // receives true ex-VAT NetSubTotal and TaxAmount.
        var homeRate = ResolveHomeTaxRate(lineItem, homeTaxRatesByGroup);

        if (isTaxExemptBasket)
        {
            if (homeRate <= 0m)
            {
                return (roundedGross, 0m);
            }

            var strippedNet = RoundCurrency(roundedGross / (1m + (homeRate / 100m)), storeCurrencyCode, currencyService);
            return (strippedNet, 0m);
        }

        if (enableCrossBorderDynamicVat && homeRate > 0m && homeRate != destRate)
        {
            var baseNet = RoundCurrency(roundedGross / (1m + (homeRate / 100m)), storeCurrencyCode, currencyService);
            var dynamicTax = destRate > 0m
                ? RoundCurrency(baseNet * (destRate / 100m), storeCurrencyCode, currencyService)
                : 0m;
            return (baseNet, dynamicTax);
        }

        if (destRate <= 0m)
        {
            return (roundedGross, 0m);
        }

        var net = RoundCurrency(roundedGross / (1m + (destRate / 100m)), storeCurrencyCode, currencyService);
        var tax = Math.Max(0m, RoundCurrency(roundedGross - net, storeCurrencyCode, currencyService));
        return (net, tax);
    }

    private static decimal ResolveHomeTaxRate(
        LineItem lineItem,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup)
    {
        if (homeTaxRatesByGroup != null &&
            lineItem.TaxGroupId.HasValue &&
            homeTaxRatesByGroup.TryGetValue(lineItem.TaxGroupId.Value, out var configuredHomeRate))
        {
            return Math.Max(0m, configuredHomeRate);
        }

        return Math.Max(0m, lineItem.TaxRate);
    }

    private static decimal RoundCurrency(decimal amount, string storeCurrencyCode, ICurrencyService? currencyService)
    {
        return currencyService != null
            ? currencyService.Round(amount, storeCurrencyCode)
            : Math.Round(amount, 2, MidpointRounding.AwayFromZero);
    }
}
