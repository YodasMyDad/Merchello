using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Tax.Services;

namespace Merchello.Core.Checkout.Extensions;

/// <summary>
/// Extension methods for display currency conversions.
/// Uses ICurrencyService for proper rounding per currency (JPY=0, BHD=3, default=2 decimals).
/// </summary>
public static class DisplayCurrencyExtensions
{
    /// <summary>
    /// Get basket totals converted to display currency with proper rounding.
    /// </summary>
    public static DisplayAmounts GetDisplayAmounts(
        this Basket? basket,
        decimal exchangeRate,
        ICurrencyService currencyService,
        string targetCurrency)
    {
        if (basket == null)
            return new DisplayAmounts(0, 0, 0, 0, 0);

        return new DisplayAmounts(
            currencyService.Round(basket.Total * exchangeRate, targetCurrency),
            currencyService.Round(basket.SubTotal * exchangeRate, targetCurrency),
            currencyService.Round(basket.Shipping * exchangeRate, targetCurrency),
            currencyService.Round(basket.Tax * exchangeRate, targetCurrency),
            currencyService.Round(basket.Discount * exchangeRate, targetCurrency)
        );
    }

    /// <summary>
    /// Get basket totals converted to display currency using StorefrontDisplayContext.
    /// Note: Basket totals already include tax (calculated by LineItemService).
    /// When DisplayPricesIncTax is enabled, also calculates tax-inclusive subtotal, shipping and message.
    /// Includes GROSS-level reconciliation to ensure displayed tax-inclusive values sum to total.
    /// </summary>
    public static DisplayAmounts GetDisplayAmounts(
        this Basket? basket,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService)
    {
        if (basket == null)
            return new DisplayAmounts(0, 0, 0, 0, 0);

        // A quote is shown in its own currency, without converting, so it costs what the merchant quoted
        if (QuoteTax.ForDisplay(basket, displayContext) is { } quote)
        {
            return quote.Basket.GetDisplayAmounts(quote.Context, currencyService);
        }

        // Detect tax-exempt baskets (either transient flag, protected flag, or taxable lines zeroed out to Tax == 0)
        var protectedData = basket.GetProtectedExtendedData();
        var parsedExempt = false;
        var hasExplicitExempt = protectedData.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var rawExempt) &&
                                bool.TryParse(rawExempt, out parsedExempt);
        var isTaxExemptBasket = hasExplicitExempt
            ? parsedExempt
            : basket.IsTaxExempt || (basket.Tax == 0m &&
                                     basket.AdjustedSubTotal > 0m &&
                                     basket.LineItems.Any(li =>
                                         li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon &&
                                         li.IsTaxable && li.TaxRate > 0m));

        // Use basket's effective shipping tax rate when context rate is null (proportional mode),
        // follow what the lines' prices include, and never inflate prices with tax for exempt buyers.
        var effectiveCatalogPricesIncludeTax = basket.GetPricesIncludeTax(displayContext.CatalogPricesIncludeTax);
        var effectiveDisplayPricesIncTax = isTaxExemptBasket && !effectiveCatalogPricesIncludeTax
            ? false
            : displayContext.DisplayPricesIncTax;
        var basketEffectiveShippingTaxRate = basket.EffectiveShippingTaxRate;
        if (!basketEffectiveShippingTaxRate.HasValue &&
            protectedData.TryGetValue(Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var rawEffectiveShippingTaxRate) &&
            decimal.TryParse(rawEffectiveShippingTaxRate, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var parsedEffectiveShippingTaxRate))
        {
            basketEffectiveShippingTaxRate = parsedEffectiveShippingTaxRate;
        }

        var effectiveContext = displayContext with
        {
            DisplayPricesIncTax = effectiveDisplayPricesIncTax,
            IsShippingTaxable = isTaxExemptBasket ? false : displayContext.IsShippingTaxable,
            ShippingTaxRate = isTaxExemptBasket ? 0m : (displayContext.ShippingTaxRate ?? basketEffectiveShippingTaxRate),
            CatalogPricesIncludeTax = effectiveCatalogPricesIncludeTax
        };

        var paymentFeeNet = basket.PaymentFee ?? 0m;
        var paymentFeeDiscount = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Discount && li.IsPaymentFeeDiscount())
            .Sum(li => Math.Abs(li.Amount));
        // Cap payment fee discount contribution to what could have applied (cannot exceed total basket.Discount)
        paymentFeeDiscount = Math.Min(paymentFeeDiscount, basket.Discount);
        // Only include post-tax IAmountAdjuster adjustments here (never pre-tax IPriceAdjuster items whose IsTaxable is false).
        var postTaxAdjustments = basket.AppliedPriceAdjustments
            .Where(a => a.IsPostTax)
            .Sum(a => a.Amount);

        // For B2B tax-exempt gross baskets where home VAT was stripped, reconcile both displayed SubTotal and Discount
        // (even when Discount > 0) so DisplaySubTotal - DisplayDiscount + DisplayShipping == DisplayTotal.
        var effectiveStoreSubTotal = basket.SubTotal;
        var effectiveStoreDiscount = basket.Discount;
        if (isTaxExemptBasket &&
            effectiveCatalogPricesIncludeTax &&
            basket.AdjustedSubTotal < basket.SubTotal)
        {
            var rawShippingDiscount = basket.LineItems
                .Where(li => li.LineItemType == LineItemType.Discount && li.IsShippingDiscount())
                .Sum(li => Math.Abs(li.Amount));
            var shippingDiscountApplied = basket.Shipping > 0m && rawShippingDiscount > 0m
                ? Math.Min(rawShippingDiscount, Math.Max(0m, basket.Discount - paymentFeeDiscount))
                : 0m;
            var storeCurrencyForRounding = !string.IsNullOrWhiteSpace(effectiveContext.StoreCurrencyCode)
                ? effectiveContext.StoreCurrencyCode
                : effectiveContext.CurrencyCode;
            (effectiveStoreSubTotal, effectiveStoreDiscount) = InvoiceTaxShippingHelper.ReconcileTaxExemptGrossSubTotalAndDiscount(
                basket.SubTotal,
                basket.Discount,
                basket.AdjustedSubTotal,
                shippingDiscountApplied + paymentFeeDiscount,
                storeCurrencyForRounding,
                currencyService);

            var prices = ShownLinePrices.For(basket, effectiveCatalogPricesIncludeTax, isTaxExemptBasket, storeCurrencyForRounding, currencyService);
            if (prices.IsMixed)
            {
                (effectiveStoreSubTotal, effectiveStoreDiscount) = (prices.SubTotal, prices.Discount);
            }
        }
        else if (!isTaxExemptBasket && basket.LineItems.Any(li => li.GetReplacedHomeTaxRate().HasValue))
        {
            // The stored subtotal holds the home country's tax, the total holds the destination's.
            var prices = ShownLinePrices.For(
                basket,
                effectiveCatalogPricesIncludeTax,
                isTaxExempt: false,
                string.IsNullOrWhiteSpace(displayContext.StoreCurrencyCode) ? displayContext.CurrencyCode : displayContext.StoreCurrencyCode,
                currencyService);
            (effectiveStoreSubTotal, effectiveStoreDiscount) = (prices.SubTotal, prices.Discount);
        }

        var baseResult = GetDisplayAmounts(
            basket.Total,
            effectiveStoreSubTotal,
            basket.Shipping,
            basket.Tax,
            effectiveStoreDiscount,
            effectiveContext,
            currencyService,
            paymentFee: paymentFeeNet,
            paymentFeeDiscount: paymentFeeDiscount,
            postTaxAdjustments: postTaxAdjustments);

        // Eliminate reverse-FX rounding drift when basket sellable lines carry currency-matching fixed PresentmentUnitPriceOverrides
        var productItemsForOverride = basket.LineItems.Where(li =>
            li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard).ToList();
        if (!isTaxExemptBasket &&
            productItemsForOverride.Count > 0 &&
            productItemsForOverride.Any(li => HasMatchingPresentmentOverride(li, effectiveContext.CurrencyCode)))
        {
            var exactDisplaySubTotal = productItemsForOverride.Sum(li => li.GetReplacedHomeTaxRate().HasValue
                ? li.GetDisplayLineItemTotal(effectiveContext, currencyService)
                : HasMatchingPresentmentOverride(li, effectiveContext.CurrencyCode)
                    ? currencyService.Round(li.ToContainerAmount(li.PresentmentUnitPriceOverride!.Value * li.Quantity, effectiveCatalogPricesIncludeTax), effectiveContext.CurrencyCode)
                    : currencyService.Round(li.ToContainerAmount(li.Amount * li.Quantity, effectiveCatalogPricesIncludeTax) * effectiveContext.ExchangeRate, effectiveContext.CurrencyCode));
            var subTotalDelta = exactDisplaySubTotal - baseResult.SubTotal;
            var minorUnitStep = 1m / (decimal)Math.Pow(10, Math.Max(0, effectiveContext.DecimalPlaces));
            var totalQuantity = productItemsForOverride.Sum(li => Math.Max(1, li.Quantity));
            var maxAllowedDrift = 5m * minorUnitStep * totalQuantity;
            if (subTotalDelta != 0m && Math.Abs(subTotalDelta) <= maxAllowedDrift)
            {
                var isZeroTotalBasket = basket.Total <= 0m || baseResult.Total <= 0m;
                var adjustedTotal = isZeroTotalBasket
                    ? 0m
                    : Math.Max(0m, currencyService.Round(baseResult.Total + subTotalDelta, effectiveContext.CurrencyCode));
                var adjustedDiscount = isZeroTotalBasket && baseResult.Discount == baseResult.SubTotal
                    ? exactDisplaySubTotal
                    : baseResult.Discount;
                baseResult = baseResult with
                {
                    SubTotal = exactDisplaySubTotal,
                    Discount = adjustedDiscount,
                    Total = adjustedTotal
                };
            }
        }

        // When DisplayPricesIncTax is enabled, apply GROSS-level reconciliation
        // This ensures the sum of tax-inclusive values equals the display total
        if (!effectiveContext.DisplayPricesIncTax)
        {
            return baseResult;
        }

        // When catalog prices already include tax (P4.1 gross base pricing), basket subtotal/discount/total
        // are already tax-inclusive — never multiply by (1 + taxRate) a second time.
        if (effectiveCatalogPricesIncludeTax)
        {
            return baseResult with
            {
                TaxInclusiveSubTotal = baseResult.SubTotal,
                TaxInclusiveDiscount = baseResult.Discount,
                TaxInclusiveShipping = effectiveContext.ShippingPricesIncludeTax
                    ? baseResult.Shipping
                    : baseResult.TaxInclusiveShipping
            };
        }

        var rate = effectiveContext.ExchangeRate;
        var currency = effectiveContext.CurrencyCode;

        // Calculate raw GROSS subtotal by summing each line item's tax-inclusive amount
        // This matches how controllers calculate display prices for individual line items
        var productItems = basket.LineItems.Where(li =>
            li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard).ToList();

        var rawGrossSubTotal = productItems.Sum(li =>
        {
            if (HasMatchingPresentmentOverride(li, currency))
            {
                var overrideTotal = li.PresentmentUnitPriceOverride!.Value * li.Quantity;
                if (li.LineItemType != LineItemType.GiftCard && li.IsTaxable && li.TaxRate > 0)
                {
                    overrideTotal *= TaxMultiplier(li.TaxRate);
                }
                return currencyService.Round(overrideTotal, currency);
            }

            var amount = li.Amount * li.Quantity;
            if (li.LineItemType != LineItemType.GiftCard && li.IsTaxable && li.TaxRate > 0)
            {
                amount *= TaxMultiplier(li.TaxRate);
            }
            return currencyService.Round(amount * rate, currency);
        });

        // Calculate accurate tax-inclusive discount from individual discount line items.
        // IMPORTANT: For percentage discounts, LineItem.Amount stores the percentage (-10),
        // NOT the monetary amount. We must resolve the actual monetary amount first, then apply tax.

        // Compute weighted effective tax rate from product line items for order-level discounts.
        // We use product TaxRate values directly (not basket.Tax/basket.SubTotal) because
        // basket.Tax is post-discount and would give a distorted rate.
        var totalProductAmount = productItems.Sum(li => li.Amount * li.Quantity);
        var orderLevelEffectiveTaxRate = totalProductAmount > 0
            ? productItems
                .Where(li => li.LineItemType != LineItemType.GiftCard && li.IsTaxable && li.TaxRate > 0)
                .Sum(li => li.Amount * li.Quantity * li.TaxRate / 100m) / totalProductAmount
            : 0m;

        var rawShippingTaxInclusiveDiscount = 0m;
        var rawProductTaxInclusiveDiscount = 0m;
        var rawPaymentFeeTaxInclusiveDiscount = 0m;
        var effectivePaymentFeeTaxRate = paymentFeeNet > 0m && basket.PaymentFeeTax > 0m
            ? (basket.PaymentFeeTax / paymentFeeNet) * 100m
            : 0m;
        foreach (var li in basket.LineItems.Where(li => li.LineItemType == LineItemType.Discount))
        {
            var parentId = li.GetParentLineItemId();
            var linkedItem = parentId.HasValue
                ? productItems.FirstOrDefault(p => p.Id == parentId.Value)
                : !string.IsNullOrEmpty(li.DependantLineItemSku)
                    ? productItems.FirstOrDefault(p => string.Equals(p.Sku, li.DependantLineItemSku, StringComparison.OrdinalIgnoreCase))
                    : null;
            var discountAmount = ResolveDiscountAmount(li, linkedItem, basket.SubTotal);
            if (li.IsShippingDiscount())
            {
                if (effectiveContext.DisplayPricesIncTax &&
                    effectiveContext.IsShippingTaxable &&
                    effectiveContext.ShippingTaxRate.HasValue &&
                    effectiveContext.ShippingTaxRate.Value > 0)
                {
                    discountAmount *= TaxMultiplier(effectiveContext.ShippingTaxRate.Value);
                }
                rawShippingTaxInclusiveDiscount += currencyService.Round(discountAmount * rate, currency);
            }
            else if (li.IsPaymentFeeDiscount())
            {
                if (effectiveContext.DisplayPricesIncTax && effectivePaymentFeeTaxRate > 0m)
                {
                    discountAmount *= TaxMultiplier(effectivePaymentFeeTaxRate);
                }
                rawPaymentFeeTaxInclusiveDiscount += currencyService.Round(discountAmount * rate, currency);
            }
            else
            {
                if (effectiveContext.DisplayPricesIncTax && linkedItem is { IsTaxable: true, TaxRate: > 0 } && linkedItem.LineItemType != LineItemType.GiftCard)
                {
                    discountAmount *= TaxMultiplier(linkedItem.TaxRate);
                }
                else if (effectiveContext.DisplayPricesIncTax && linkedItem == null && orderLevelEffectiveTaxRate > 0)
                {
                    // Order-level discount: use weighted effective tax rate from product line items
                    discountAmount *= 1 + orderLevelEffectiveTaxRate;
                }
                rawProductTaxInclusiveDiscount += currencyService.Round(discountAmount * rate, currency);
            }
        }

        // Cap each discount bucket against its gross base so stacked discounts never distort subtotal reconciliation
        var cappedShippingDiscount = Math.Min(rawShippingTaxInclusiveDiscount, Math.Max(0m, baseResult.TaxInclusiveShipping));
        var cappedProductDiscount = Math.Min(rawProductTaxInclusiveDiscount, Math.Max(0m, rawGrossSubTotal));
        var displayGrossPaymentFee = currencyService.Round((paymentFeeNet + basket.PaymentFeeTax + paymentFeeDiscount) * rate, currency);
        var cappedPaymentFeeDiscount = Math.Min(rawPaymentFeeTaxInclusiveDiscount, Math.Max(0m, displayGrossPaymentFee));
        var accurateTaxInclusiveDiscount = currencyService.Round(cappedProductDiscount + cappedShippingDiscount + cappedPaymentFeeDiscount, currency);

        var resultWithDiscount = baseResult with { TaxInclusiveDiscount = accurateTaxInclusiveDiscount };

        var displayPaymentFeeIncTax = currencyService.Round((paymentFeeNet + basket.PaymentFeeTax) * rate, currency);
        var displayPostTaxAdjustments = currencyService.Round(postTaxAdjustments * rate, currency);

        // Use centralized reconciliation method (excluding payment fee & payment fee discount mismatch from subtotal)
        var reconciledGrossSubTotal = ReconcileTaxInclusiveSubTotal(
            rawGrossSubTotal,
            productItems.Count,
            resultWithDiscount.Total,
            resultWithDiscount.TaxInclusiveShipping,
            currencyService.Round(cappedProductDiscount + cappedShippingDiscount, currency),
            displayPaymentFeeIncTax + displayPostTaxAdjustments);

        return resultWithDiscount with { TaxInclusiveSubTotal = reconciledGrossSubTotal };
    }

    /// <summary>
    /// Get display amounts from raw values (used by both basket and confirmation flows).
    /// Handles currency conversion, tax-inclusive pricing, and tax reconciliation.
    /// </summary>
    public static DisplayAmounts GetDisplayAmounts(
        decimal total,
        decimal subTotal,
        decimal shippingAmount,
        decimal taxAmount,
        decimal discount,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService,
        decimal paymentFee = 0m,
        decimal paymentFeeDiscount = 0m,
        decimal postTaxAdjustments = 0m)
    {
        var rate = displayContext.ExchangeRate;
        var currency = displayContext.CurrencyCode;

        var displayTotal = currencyService.Round(total * rate, currency);
        var displaySubTotal = currencyService.Round(subTotal * rate, currency);
        var displayDiscount = currencyService.Round(discount * rate, currency);
        var displayPaymentFee = paymentFee != 0m ? currencyService.Round(paymentFee * rate, currency) : 0m;
        var displayPaymentFeeDiscount = paymentFeeDiscount != 0m ? currencyService.Round(paymentFeeDiscount * rate, currency) : 0m;
        var displayPostTaxAdjustments = postTaxAdjustments != 0m ? currencyService.Round(postTaxAdjustments * rate, currency) : 0m;

        // Always calculate NET shipping for tax reconciliation formula
        var netShipping = currencyService.Round(shippingAmount * rate, currency);

        // Calculate shipping for display - apply tax if DisplayPricesIncTax is enabled and shipping prices do not already include tax
        decimal shipping;
        decimal taxInclusiveShipping;

        if (displayContext.ShippingPricesIncludeTax)
        {
            // Shipping amount is already tax-inclusive (P4.1 gross shipping) — never multiply by (1 + taxRate) again
            shipping = netShipping;
            taxInclusiveShipping = netShipping;
        }
        else if (displayContext.DisplayPricesIncTax && shippingAmount > 0 &&
            displayContext.IsShippingTaxable && displayContext.ShippingTaxRate.HasValue)
        {
            // Use the configured shipping tax rate from the provider
            var shippingTaxRate = displayContext.ShippingTaxRate.Value;

            // Tax-inclusive shipping = NET shipping × (1 + taxRate/100) × exchangeRate
            taxInclusiveShipping = currencyService.Round(shippingAmount * TaxMultiplier(shippingTaxRate) * rate, currency);
            shipping = taxInclusiveShipping;
        }
        else
        {
            // No rate available - show net shipping
            shipping = netShipping;
            taxInclusiveShipping = shipping;
        }

        // Reconcile tax to prevent rounding discrepancies when currency conversion AND DisplayIncTax are both active.
        // Subtract payment fees (plus payment-fee discount already included in displayDiscount) and post-tax adjusters
        // so non-tax components are never falsely absorbed into DisplayTax.
        var tax = displayContext.CatalogPricesIncludeTax
            ? currencyService.Round(taxAmount * rate, currency)
            : Math.Max(0, displayTotal - displaySubTotal + displayDiscount - netShipping - displayPaymentFee - displayPaymentFeeDiscount - displayPostTaxAdjustments);

        // Tax-inclusive calculations (subtotal is calculated from line items in the controller)
        var taxInclusiveSubTotal = displayContext.CatalogPricesIncludeTax
            ? displaySubTotal
            : displaySubTotal + tax;
        string? taxIncludedMessage = null;

        if (displayContext.DisplayPricesIncTax && tax > 0)
        {
            taxIncludedMessage = $"Including {currencyService.FormatWithSymbol(tax, displayContext.CurrencySymbol, displayContext.DecimalPlaces)} in taxes";
        }

        // Calculate tax-inclusive discount using the effective tax rate
        // When catalog prices already include tax, discount is already gross.
        decimal taxInclusiveDiscount = displayDiscount;
        if (!displayContext.CatalogPricesIncludeTax && displayContext.DisplayPricesIncTax && displayDiscount > 0 && displaySubTotal > 0)
        {
            // Effective tax rate = tax / subtotal (as a multiplier, e.g., 0.20 for 20%)
            var effectiveTaxRate = tax / displaySubTotal;
            taxInclusiveDiscount = currencyService.Round(displayDiscount * (1 + effectiveTaxRate), currency);
        }

        return new DisplayAmounts(
            displayTotal, displaySubTotal, shipping, tax, displayDiscount,
            displayContext.DisplayPricesIncTax,
            taxInclusiveSubTotal,
            taxIncludedMessage,
            taxInclusiveShipping,
            taxInclusiveDiscount
        );
    }

    /// <summary>
    /// The context to show one line in. When a basket holds prices with and without tax, a tax-exempt buyer sees every
    /// line without tax, as the subtotal is.
    /// </summary>
    internal static StorefrontDisplayContext ForLine(
        this StorefrontDisplayContext displayContext,
        LineItem? lineItem,
        Basket basket,
        bool isTaxExempt) =>
        isTaxExempt && lineItem != null && basket.LineItems.HasMixedTaxBasis(displayContext.CatalogPricesIncludeTax)
            ? displayContext with { CatalogPricesIncludeTax = false, DisplayPricesIncTax = false }
            : displayContext;

    /// <summary>
    /// Get line item total converted to display currency.
    /// </summary>
    public static decimal GetDisplayTotal(
        this LineItem lineItem,
        decimal exchangeRate,
        ICurrencyService currencyService,
        string targetCurrency)
    {
        return currencyService.Round(
            lineItem.Amount * lineItem.Quantity * exchangeRate,
            targetCurrency);
    }

    /// <summary>
    /// Get line item display total, optionally including tax.
    /// When DisplayPricesIncTax = true: amount × (1 + taxRate/100) × quantity × exchangeRate
    /// </summary>
    public static decimal GetDisplayLineItemTotal(
        this LineItem lineItem,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService)
    {
        if (lineItem.GetReplacedHomeTaxRate().HasValue)
        {
            return GetDisplayAmountWithDestinationTax(lineItem, lineItem.Quantity, displayContext, currencyService);
        }

        var isTaxableProduct = lineItem.LineItemType != LineItemType.GiftCard && lineItem.IsTaxable && lineItem.TaxRate > 0;
        if (HasMatchingPresentmentOverride(lineItem, displayContext.CurrencyCode))
        {
            var overrideTotal = lineItem.ToContainerAmount(lineItem.PresentmentUnitPriceOverride!.Value * lineItem.Quantity, displayContext.CatalogPricesIncludeTax);
            if (displayContext.DisplayPricesIncTax && !displayContext.CatalogPricesIncludeTax && isTaxableProduct)
            {
                overrideTotal *= TaxMultiplier(lineItem.TaxRate);
            }

            return currencyService.Round(overrideTotal, displayContext.CurrencyCode);
        }

        var amount = lineItem.ToContainerAmount(lineItem.Amount * lineItem.Quantity, displayContext.CatalogPricesIncludeTax);

        // Apply tax if enabled and item is taxable (never double-tax when catalog prices already include tax)
        if (displayContext.DisplayPricesIncTax && !displayContext.CatalogPricesIncludeTax && isTaxableProduct)
        {
            amount *= TaxMultiplier(lineItem.TaxRate);
        }

        return currencyService.Round(amount * displayContext.ExchangeRate, displayContext.CurrencyCode);
    }

    /// <summary>
    /// Get line item unit price for display, optionally including tax.
    /// When DisplayPricesIncTax = true: amount × (1 + taxRate/100) × exchangeRate
    /// </summary>
    public static decimal GetDisplayLineItemUnitPrice(
        this LineItem lineItem,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService)
    {
        if (lineItem.GetReplacedHomeTaxRate().HasValue)
        {
            return GetDisplayAmountWithDestinationTax(lineItem, 1, displayContext, currencyService);
        }

        var isTaxableProduct = lineItem.LineItemType != LineItemType.GiftCard && lineItem.IsTaxable && lineItem.TaxRate > 0;
        if (HasMatchingPresentmentOverride(lineItem, displayContext.CurrencyCode))
        {
            var overrideUnit = lineItem.ToContainerAmount(lineItem.PresentmentUnitPriceOverride!.Value, displayContext.CatalogPricesIncludeTax);
            if (displayContext.DisplayPricesIncTax && !displayContext.CatalogPricesIncludeTax && isTaxableProduct)
            {
                overrideUnit *= TaxMultiplier(lineItem.TaxRate);
            }

            return currencyService.Round(overrideUnit, displayContext.CurrencyCode);
        }

        var amount = lineItem.ToContainerAmount(lineItem.Amount, displayContext.CatalogPricesIncludeTax);

        // Apply tax if enabled and item is taxable (never double-tax when catalog prices already include tax)
        if (displayContext.DisplayPricesIncTax && !displayContext.CatalogPricesIncludeTax && isTaxableProduct)
        {
            amount *= TaxMultiplier(lineItem.TaxRate);
        }

        return currencyService.Round(amount * displayContext.ExchangeRate, displayContext.CurrencyCode);
    }

    /// <summary>
    /// The price of a line whose home tax is replaced by the destination's, as the totals count it.
    /// </summary>
    private static decimal GetDisplayAmountWithDestinationTax(
        LineItem lineItem,
        int quantity,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService)
    {
        var unitPrice = HasMatchingPresentmentOverride(lineItem, displayContext.CurrencyCode)
            ? lineItem.PresentmentUnitPriceOverride!.Value
            : lineItem.Amount * displayContext.ExchangeRate;
        var amount = lineItem.ToDestinationAmount(
            currencyService.Round(unitPrice * quantity, displayContext.CurrencyCode), currencyService, displayContext.CurrencyCode);
        return displayContext.CatalogPricesIncludeTax || displayContext.DisplayPricesIncTax
            ? amount
            : currencyService.Round(amount / TaxMultiplier(lineItem.TaxRate), displayContext.CurrencyCode);
    }

    public static bool HasMatchingPresentmentOverride(this LineItem lineItem, string? targetCurrencyCode)
    {
        if (!lineItem.PresentmentUnitPriceOverride.HasValue)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(targetCurrencyCode))
        {
            return true;
        }

        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency, out var rawCurrency))
        {
            // Fail closed when target currency is known and override currency tag is absent,
            // preventing cross-currency reuse of a fixed presentment amount (e.g., JPY 15000 charged as USD $15000).
            return false;
        }

        var overrideCurrency = rawCurrency.UnwrapJsonElement()?.ToString();
        return !string.IsNullOrWhiteSpace(overrideCurrency) &&
               string.Equals(overrideCurrency, targetCurrencyCode, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Get line item unit price for display, including linked add-ons for parent product/custom lines.
    /// </summary>
    public static decimal GetDisplayLineItemUnitPriceWithAddons(
        this LineItem lineItem,
        IEnumerable<LineItem> allLineItems,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService)
    {
        var unitPrice = lineItem.GetDisplayLineItemUnitPrice(displayContext, currencyService);
        if (lineItem.LineItemType is not (LineItemType.Product or LineItemType.Custom))
        {
            return unitPrice;
        }

        var addonsUnitPrice = allLineItems
            .Where(addon => addon.IsAddonLinkedToParent(lineItem))
            .Sum(addon => addon.GetDisplayLineItemUnitPrice(displayContext, currencyService));

        return unitPrice + addonsUnitPrice;
    }

    /// <summary>
    /// Get line item total for display, including linked add-ons for parent product/custom lines.
    /// </summary>
    public static decimal GetDisplayLineItemTotalWithAddons(
        this LineItem lineItem,
        IEnumerable<LineItem> allLineItems,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService)
    {
        var lineTotal = lineItem.GetDisplayLineItemTotal(displayContext, currencyService);
        if (lineItem.LineItemType is not (LineItemType.Product or LineItemType.Custom))
        {
            return lineTotal;
        }

        var addonsLineTotal = allLineItems
            .Where(addon => addon.IsAddonLinkedToParent(lineItem))
            .Sum(addon => addon.GetDisplayLineItemTotal(displayContext, currencyService));

        return lineTotal + addonsLineTotal;
    }

    /// <summary>
    /// Get checkout line item unit price including linked add-ons for parent product/custom lines.
    /// </summary>
    public static decimal GetDisplayLineItemUnitPriceWithAddons(
        this CheckoutLineItemDto lineItem,
        IEnumerable<CheckoutLineItemDto> allLineItems)
    {
        var unitPrice = lineItem.DisplayUnitPrice;
        if (lineItem.LineItemType is not (LineItemType.Product or LineItemType.Custom))
        {
            return unitPrice;
        }

        var addonsUnitPrice = allLineItems
            .Where(addon => IsAddonLinkedToParent(addon, lineItem))
            .Sum(addon => addon.DisplayUnitPrice);

        return unitPrice + addonsUnitPrice;
    }

    /// <summary>
    /// Get checkout line item total including linked add-ons for parent product/custom lines.
    /// </summary>
    public static decimal GetDisplayLineItemTotalWithAddons(
        this CheckoutLineItemDto lineItem,
        IEnumerable<CheckoutLineItemDto> allLineItems)
    {
        var lineTotal = lineItem.DisplayLineTotal;
        if (lineItem.LineItemType is not (LineItemType.Product or LineItemType.Custom))
        {
            return lineTotal;
        }

        var addonsLineTotal = allLineItems
            .Where(addon => IsAddonLinkedToParent(addon, lineItem))
            .Sum(addon => addon.DisplayLineTotal);

        return lineTotal + addonsLineTotal;
    }

    /// <summary>
    /// Get discount amount converted to display currency.
    /// </summary>
    public static decimal GetDisplayDiscountAmount(
        this LineItem discountItem,
        decimal exchangeRate,
        ICurrencyService currencyService,
        string targetCurrency)
    {
        return currencyService.Round(
            Math.Abs(discountItem.Amount * discountItem.Quantity) * exchangeRate,
            targetCurrency);
    }

    /// <summary>
    /// Get discount display amount, optionally including tax portion.
    /// When the discount is on a taxable item and DisplayPricesIncTax = true, the discount should also include tax.
    /// IMPORTANT: Resolves actual monetary amount for percentage discounts (where Amount stores the percentage, not dollars).
    /// </summary>
    public static decimal GetDisplayDiscountTotal(
        this LineItem discountItem,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService,
        decimal? linkedItemTaxRate = null,
        LineItem? linkedItem = null,
        decimal subTotal = 0m)
    {
        var amount = discountItem.ToContainerDiscountAmount(
            ResolveDiscountAmount(discountItem, linkedItem, subTotal),
            linkedItem,
            displayContext.CatalogPricesIncludeTax);

        // If discount is on a taxable item and prices include tax (NET catalog), the discount should too.
        // Never multiply by (1 + taxRate) again when catalog prices already include tax (gross mode).
        if (displayContext.DisplayPricesIncTax && !displayContext.CatalogPricesIncludeTax && linkedItemTaxRate is > 0)
        {
            amount *= TaxMultiplier(linkedItemTaxRate.Value);
        }

        return currencyService.Round(amount * displayContext.ExchangeRate, displayContext.CurrencyCode);
    }

    /// <summary>
    /// The same for a discount in a basket. Where a line's home tax is replaced by the destination's, the discount is
    /// worth more or less in the same proportion.
    /// </summary>
    internal static decimal GetDisplayDiscountTotal(
        this LineItem discountItem,
        Basket basket,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService,
        decimal? linkedItemTaxRate,
        LineItem? linkedItem)
    {
        var amount = discountItem.GetDisplayDiscountTotal(displayContext, currencyService, linkedItemTaxRate, linkedItem, basket.SubTotal);
        var factor = discountItem.GetDiscountTaxFactor(linkedItem, basket.LineItems, displayContext.CatalogPricesIncludeTax);
        return factor == 1m ? amount : currencyService.Round(amount * factor, displayContext.CurrencyCode);
    }

    /// <summary>
    /// Resolve the actual monetary discount amount from a discount line item.
    /// For percentage discounts, Amount stores the percentage (e.g., -10 for 10% off),
    /// so we must calculate the monetary amount from the linked product's price.
    /// For fixed amount discounts, Amount stores the monetary amount directly.
    /// </summary>
    public static decimal ResolveDiscountAmount(
        LineItem discountItem,
        LineItem? linkedItem,
        decimal subTotal)
    {
        var discountValueType = discountItem.ExtendedData.TryGetValue(
            Constants.ExtendedDataKeys.DiscountValueType, out var dvtObj)
            ? dvtObj.UnwrapJsonElement()?.ToString()
            : null;

        var discountValue = discountItem.ExtendedData.TryGetValue(
            Constants.ExtendedDataKeys.DiscountValue, out var dvObj)
            ? Convert.ToDecimal(dvObj.UnwrapJsonElement(), CultureInfo.InvariantCulture)
            : Math.Abs(discountItem.Amount);

        return discountValueType switch
        {
            nameof(DiscountValueType.Percentage) when linkedItem != null =>
                linkedItem.Amount * linkedItem.Quantity * (discountValue / 100m),
            nameof(DiscountValueType.Percentage) =>
                subTotal * (discountValue / 100m),
            nameof(DiscountValueType.Free) when linkedItem != null =>
                linkedItem.Amount * linkedItem.Quantity,
            _ => Math.Abs(discountItem.Amount * discountItem.Quantity)
        };
    }

    /// <summary>
    /// Get shipping option cost for display, optionally including tax.
    /// When DisplayPricesIncTax = true and shipping is taxable: cost × (1 + taxRate/100) × exchangeRate
    /// Uses shipping tax rate from ITaxProviderManager via StorefrontDisplayContext.
    /// </summary>
    public static decimal GetDisplayShippingOptionCost(
        decimal cost,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService,
        bool ratesIncludeTax = false)
    {
        var rate = displayContext.ExchangeRate;
        var currency = displayContext.CurrencyCode;

        var destinationTaxRate = displayContext.IsShippingTaxable ? displayContext.ShippingTaxRate : 0m;
        if (displayContext.ShippingPricesIncludeTax &&
            !ratesIncludeTax &&
            destinationTaxRate.HasValue &&
            CrossBorderTax.Applies(displayContext.CrossBorderHomeShippingTaxRate, destinationTaxRate.Value))
        {
            return CrossBorderTax.ConvertShipping(
                currencyService.Round(cost * rate, currency),
                displayContext.CrossBorderHomeShippingTaxRate.Value,
                destinationTaxRate.Value,
                currencyService,
                currency);
        }

        if (displayContext.DisplayPricesIncTax &&
            !displayContext.ShippingPricesIncludeTax &&
            !ratesIncludeTax &&
            displayContext.IsShippingTaxable &&
            displayContext.ShippingTaxRate.HasValue)
        {
            var shippingTaxRate = displayContext.ShippingTaxRate.Value;
            return currencyService.Round(cost * TaxMultiplier(shippingTaxRate) * rate, currency);
        }

        return currencyService.Round(cost * rate, currency);
    }

    /// <summary>
    /// Reconcile tax-inclusive subtotal to ensure displayed values sum correctly.
    /// Only applies reconciliation when there are multiple product items.
    /// With a single item, the subtotal must match the line item exactly (customer expectation).
    /// </summary>
    public static decimal ReconcileTaxInclusiveSubTotal(
        decimal rawGrossSubTotal,
        int productItemCount,
        decimal displayTotal,
        decimal taxInclusiveShipping,
        decimal taxInclusiveDiscount,
        decimal nonProductCharges = 0m)
    {
        // Only apply GROSS reconciliation when there are multiple product items.
        // With a single item, the subtotal must match the line item exactly.
        // With multiple items, a 1p discrepancy is hidden in the sum, so we can reconcile.
        if (productItemCount <= 1)
        {
            return rawGrossSubTotal;
        }

        // GROSS reconciliation formula:
        // TaxInclusiveSubTotal + TaxInclusiveShipping + NonProductCharges - TaxInclusiveDiscount = displayTotal
        var expectedSum = displayTotal;
        var actualSum = rawGrossSubTotal + taxInclusiveShipping + nonProductCharges - taxInclusiveDiscount;
        var discrepancy = expectedSum - actualSum;

        return rawGrossSubTotal + discrepancy;
    }

    /// <summary>
    /// Calculates the tax-inclusive discount for confirmation page display.
    /// Determines the correct tax rate to apply based on whether discounts are linked
    /// to specific products (use linked product rate), order-level (use weighted rate),
    /// or linked to non-taxable products (no tax).
    /// </summary>
    public static decimal CalculateConfirmationTaxInclusiveDiscount(
        IList<CheckoutLineItemDto> lineItems,
        decimal displayDiscount,
        ICurrencyService currencyService,
        string currency,
        bool isShippingTaxable = false,
        decimal? shippingTaxRate = null)
    {
        if (displayDiscount <= 0) return displayDiscount;

        var discountLineItems = lineItems
            .Where(li => li.LineItemType == LineItemType.Discount)
            .ToList();

        if (discountLineItems.Count == 0) return displayDiscount;

        var productLines = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

        var weightedTaxRate = lineItems.GetWeightedEffectiveTaxRate();

        // When individual discount line items carry monetary amounts, calculate each line with its own exact tax rate
        // (shipping tax rate for FreeShipping, linked product rate for product/BOGO discounts, weighted rate for order discounts).
        var rawLineTotals = discountLineItems
            .Select(dli =>
            {
                var amount = Math.Abs(dli.DisplayLineTotal != 0m ? dli.DisplayLineTotal : dli.LineTotal);
                return (LineItem: dli, Amount: amount);
            })
            .ToList();

        var totalRawLineAmount = rawLineTotals.Sum(x => x.Amount);
        if (totalRawLineAmount > 0m)
        {
            var scale = displayDiscount / totalRawLineAmount;
            var totalTaxInclusive = 0m;

            foreach (var (dli, rawAmount) in rawLineTotals)
            {
                if (rawAmount <= 0m) continue;
                var effectiveNet = rawAmount * scale;

                if (dli.IsShippingDiscount)
                {
                    var shippingGross = isShippingTaxable && shippingTaxRate is > 0m
                        ? effectiveNet * TaxMultiplier(shippingTaxRate.Value)
                        : effectiveNet;
                    totalTaxInclusive += currencyService.Round(shippingGross, currency);
                }
                else if (!string.IsNullOrEmpty(dli.ParentLineItemId) || !string.IsNullOrEmpty(dli.DependantLineItemSku))
                {
                    var linked = !string.IsNullOrEmpty(dli.ParentLineItemId)
                        ? productLines.FirstOrDefault(p => string.Equals(p.Id.ToString(), dli.ParentLineItemId, StringComparison.OrdinalIgnoreCase))
                        : null;
                    linked ??= !string.IsNullOrEmpty(dli.DependantLineItemSku)
                        ? productLines.FirstOrDefault(p => string.Equals(p.Sku, dli.DependantLineItemSku, StringComparison.OrdinalIgnoreCase))
                        : null;

                    var linkedGross = linked is { IsTaxable: true, TaxRate: > 0m }
                        ? effectiveNet * TaxMultiplier(linked.TaxRate)
                        : effectiveNet;
                    totalTaxInclusive += currencyService.Round(linkedGross, currency);
                }
                else
                {
                    var orderGross = weightedTaxRate > 0m
                        ? effectiveNet * (1m + weightedTaxRate)
                        : effectiveNet;
                    totalTaxInclusive += currencyService.Round(orderGross, currency);
                }
            }

            return currencyService.Round(totalTaxInclusive, currency);
        }

        // Fallback when synthetic discount lines omit LineTotal/DisplayLineTotal:
        if (discountLineItems.All(dli => dli.IsShippingDiscount))
        {
            return isShippingTaxable && shippingTaxRate is > 0m
                ? currencyService.Round(displayDiscount * TaxMultiplier(shippingTaxRate.Value), currency)
                : displayDiscount;
        }

        // Determine if any non-shipping discounts are truly order-level (no linked product)
        var nonShippingDiscounts = discountLineItems.Where(dli => !dli.IsShippingDiscount).ToList();
        var hasOrderLevelDiscounts = nonShippingDiscounts
            .Any(dli => string.IsNullOrEmpty(dli.DependantLineItemSku) && string.IsNullOrEmpty(dli.ParentLineItemId));

        // Find tax rates for all discount-linked products (including 0%-rated / non-taxable items)
        var linkedTaxRates = nonShippingDiscounts
            .Where(dli => !string.IsNullOrEmpty(dli.DependantLineItemSku) || !string.IsNullOrEmpty(dli.ParentLineItemId))
            .Select(dli =>
            {
                var linked = !string.IsNullOrEmpty(dli.ParentLineItemId)
                    ? productLines.FirstOrDefault(p => string.Equals(p.Id.ToString(), dli.ParentLineItemId, StringComparison.OrdinalIgnoreCase))
                    : null;
                linked ??= !string.IsNullOrEmpty(dli.DependantLineItemSku)
                    ? productLines.FirstOrDefault(p => string.Equals(p.Sku, dli.DependantLineItemSku, StringComparison.OrdinalIgnoreCase))
                    : null;
                return linked is { IsTaxable: true, TaxRate: > 0 } ? linked.TaxRate : 0m;
            })
            .Distinct()
            .ToList();

        if (!hasOrderLevelDiscounts && linkedTaxRates.Count == 1)
        {
            return linkedTaxRates[0] > 0
                ? currencyService.Round(displayDiscount * TaxMultiplier(linkedTaxRates[0]), currency)
                : displayDiscount;
        }

        if (hasOrderLevelDiscounts || linkedTaxRates.Any(r => r > 0))
        {
            return weightedTaxRate > 0
                ? currencyService.Round(displayDiscount * (1 + weightedTaxRate), currency)
                : displayDiscount;
        }

        return displayDiscount;
    }

    /// <summary>
    /// Computes a weighted effective tax rate from product/custom/addon line items.
    /// Uses actual TaxRate values from products, not basket-level Tax/SubTotal (which is
    /// distorted because tax is calculated on the post-discount amount).
    /// </summary>
    public static decimal GetWeightedEffectiveTaxRate(this IEnumerable<CheckoutLineItemDto> lineItems)
    {
        var productItems = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard)
            .ToList();
        var totalAmount = productItems.Sum(li => li.UnitPrice * li.Quantity);
        return totalAmount > 0
            ? productItems
                .Where(li => li.LineItemType != LineItemType.GiftCard && li.IsTaxable && li.TaxRate > 0)
                .Sum(li => li.UnitPrice * li.Quantity * li.TaxRate / 100m) / totalAmount
            : 0m;
    }

    /// <summary>
    /// Calculate the raw tax-inclusive subtotal from checkout confirmation line items.
    /// Filters to product/custom/addon/giftcard items, applies the tax formula, rounds per currency, and sums.
    /// </summary>
    public static (decimal RawSubTotal, int ProductItemCount) GetRawTaxInclusiveSubTotal(
        this IEnumerable<CheckoutLineItemDto> lineItems,
        bool displayPricesIncTax,
        ICurrencyService currencyService,
        string currency)
    {
        var productItems = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard)
            .ToList();

        var rawSubTotal = productItems.Sum(li =>
        {
            var amount = li.DisplayLineTotal;
            if (displayPricesIncTax && li.LineItemType != LineItemType.GiftCard && li.IsTaxable && li.TaxRate > 0)
            {
                amount *= TaxMultiplier(li.TaxRate);
            }
            return currencyService.Round(amount, currency);
        });

        return (rawSubTotal, productItems.Count);
    }

    private static decimal TaxMultiplier(decimal taxRate) => 1 + (taxRate / 100m);

    private static bool IsAddonLinkedToParent(CheckoutLineItemDto addonLineItem, CheckoutLineItemDto parentLineItem)
    {
        if (addonLineItem.LineItemType != LineItemType.Addon)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(addonLineItem.ParentLineItemId) &&
            !string.IsNullOrWhiteSpace(parentLineItem.Id.ToString()))
        {
            return string.Equals(
                addonLineItem.ParentLineItemId,
                parentLineItem.Id.ToString(),
                StringComparison.OrdinalIgnoreCase);
        }

        if (string.IsNullOrWhiteSpace(addonLineItem.DependantLineItemSku) || string.IsNullOrWhiteSpace(parentLineItem.Sku))
        {
            return false;
        }

        return string.Equals(
            addonLineItem.DependantLineItemSku,
            parentLineItem.Sku,
            StringComparison.OrdinalIgnoreCase);
    }
}
