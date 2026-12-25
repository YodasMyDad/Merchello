using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;

namespace Merchello.Core.Accounting.Services;

public class LineItemService(
    ICurrencyService currencyService,
    ITaxCalculationService taxCalculationService,
    LineItemFactory lineItemFactory) : ILineItemService
{
    public List<string> AddLineItem(List<LineItem> currentLineItems, LineItem newLineItem)
    {
        var errors = newLineItem.ValidateLineItem();
        if (errors.Any())
        {
            return errors;
        }

        var sameLineItem =
            currentLineItems.FirstOrDefault(x => AreEquivalentForMerge(x, newLineItem));

        if (sameLineItem != null)
        {
            var mergedQuantity = (long)sameLineItem.Quantity + newLineItem.Quantity;
            if (mergedQuantity <= 0)
            {
                errors.Add("Quantity is less than or equal to zero");
                return errors;
            }

            if (mergedQuantity > Constants.Basket.MaxLineItemQuantity)
            {
                errors.Add($"Quantity cannot exceed {Constants.Basket.MaxLineItemQuantity}");
                return errors;
            }

            newLineItem.Quantity = (int)mergedQuantity;

            // Preserve active frozen unit price when merging additional units onto an existing line item
            if (sameLineItem.FrozenUnitPrice.HasValue)
            {
                newLineItem.Amount = sameLineItem.Amount;
                newLineItem.FrozenUnitPrice = sameLineItem.FrozenUnitPrice;
                newLineItem.PriceFrozenAtUtc = sameLineItem.PriceFrozenAtUtc;
                newLineItem.CopyPricesIncludeTaxFrom(sameLineItem);

                // The price in the shopper's currency and the plan's next payments belong to that same frozen price
                newLineItem.OriginalAmount = sameLineItem.OriginalAmount;
                newLineItem.PresentmentUnitPriceOverride = sameLineItem.PresentmentUnitPriceOverride;
                newLineItem.PriceListId = sameLineItem.PriceListId;
                newLineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency);
                newLineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.FrozenPriceFromQuantity);
                newLineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionRecurringUnitAmount);
                newLineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionRecurringPresentmentUnitAmount);
            }
            // Preserve fixed price-list override if the incoming line did not supply a newer override
            else if (!newLineItem.PresentmentUnitPriceOverride.HasValue && sameLineItem.PresentmentUnitPriceOverride.HasValue)
            {
                newLineItem.PresentmentUnitPriceOverride = sameLineItem.PresentmentUnitPriceOverride;
                newLineItem.PriceListId ??= sameLineItem.PriceListId;
            }

            foreach (var extendedDataEntry in sameLineItem.ExtendedData)
            {
                newLineItem.ExtendedData.TryAdd(extendedDataEntry.Key, extendedDataEntry.Value);
            }

            newLineItem.Id = sameLineItem.Id;
            currentLineItems.RemoveAll(x => x.Id == sameLineItem.Id);
            currentLineItems.Add(newLineItem);
        }
        else
        {
            currentLineItems.Add(newLineItem);
        }

        return errors;
    }

    private static bool AreEquivalentForMerge(LineItem existingLineItem, LineItem newLineItem)
    {
        if (existingLineItem.LineItemType != newLineItem.LineItemType)
        {
            return false;
        }

        if (!string.Equals(existingLineItem.Sku, newLineItem.Sku, StringComparison.Ordinal))
        {
            return false;
        }

        if (newLineItem.LineItemType == LineItemType.Addon)
        {
            var existingParentId = existingLineItem.GetParentLineItemId();
            var newParentId = newLineItem.GetParentLineItemId();
            if (existingParentId.HasValue || newParentId.HasValue)
            {
                return existingParentId == newParentId;
            }

            return string.Equals(
                existingLineItem.DependantLineItemSku,
                newLineItem.DependantLineItemSku,
                StringComparison.OrdinalIgnoreCase);
        }

        if (newLineItem.LineItemType is LineItemType.Product or LineItemType.Custom)
        {
            var existingSignature = existingLineItem.GetAddonSelectionSignature() ?? string.Empty;
            var newSignature = newLineItem.GetAddonSelectionSignature() ?? string.Empty;
            if (!string.Equals(existingSignature, newSignature, StringComparison.Ordinal))
            {
                return false;
            }

            var existingCustomHash = CustomAndProtectedPropertiesExtensions.ComputeCustomPropertiesHash(existingLineItem.CustomPropertiesJson);
            var newCustomHash = CustomAndProtectedPropertiesExtensions.ComputeCustomPropertiesHash(newLineItem.CustomPropertiesJson);
            if (!string.Equals(existingCustomHash, newCustomHash, StringComparison.Ordinal))
            {
                return false;
            }

            return string.Equals(
                existingLineItem.GetSellingPlanMergeKey(),
                newLineItem.GetSellingPlanMergeKey(),
                StringComparison.Ordinal);
        }

        return true;
    }

    public CalculateLineItemsResult CalculateFromLineItems(CalculateLineItemsParameters parameters)
    {
        var lineItems = parameters.LineItems;
        var currencyCode = parameters.CurrencyCode;
        var shippingAmount = currencyService.Round(parameters.ShippingAmount, currencyCode);
        var isTaxExempt = parameters.IsTaxExempt;
        var isShippingTaxable = !isTaxExempt && parameters.IsShippingTaxable;
        var shippingTaxRate = isTaxExempt
            ? (parameters.ShippingPricesIncludeTax ? parameters.ShippingTaxRate : 0m)
            : parameters.ShippingTaxRate;

        // Separate sellable items (products, custom items, add-ons, and gift card purchases) from discount items
        var productItems = lineItems.Where(li =>
            li.LineItemType == LineItemType.Product ||
            li.LineItemType == LineItemType.Custom ||
            li.LineItemType == LineItemType.Addon ||
            li.LineItemType == LineItemType.GiftCard).ToList();

        var discountItems = lineItems.Where(li => li.LineItemType == LineItemType.Discount).ToList();

        // Separate shipping discounts (FreeShipping) and payment-fee discounts (PaymentFeeReward)
        // from product/order discounts so each reduces its own target base & tax cleanly.
        var shippingDiscounts = discountItems.Where(d => d.IsShippingDiscount()).ToList();
        var paymentFeeDiscounts = discountItems.Where(d => d.IsPaymentFeeDiscount()).ToList();
        var itemAndOrderDiscounts = discountItems
            .Where(d => !d.IsShippingDiscount() && !d.IsPaymentFeeDiscount())
            .ToList();

        // Some lines are priced with tax and some without: the order counts as tax inclusive.
        var mixedLines = productItems.HasMixedTaxBasis(parameters.PricesIncludeTax)
            ? MixedTaxBasisLines.Create(lineItems, parameters.PricesIncludeTax, currencyService, currencyCode, parameters.RoundingMode)
            : null;
        var pricesIncludeTax = parameters.PricesIncludeTax || mixedLines != null;

        // Calculate subtotal from sellable items
        var subTotal = productItems.Sum(li =>
            currencyService.Round(li.Amount * li.Quantity, currencyCode));

        // Get taxable items (needed for after-tax discount calculations); purchased gift cards are non-taxable at purchase
        var taxableItems = productItems.Where(li => li.LineItemType != LineItemType.GiftCard && li.IsTaxable).ToList();

        // Separate non-tax-reducing price-adjuster credits (Amount < 0 && !IsTaxable) so they reduce
        // Discount/AdjustedSubTotal/Total without reducing tax or triggering after-tax reverse calculation (S03-04).
        var nonTaxReducingDiscounts = itemAndOrderDiscounts.Where(d => d.IsNonTaxReducingDiscount()).ToList();
        var taxReducingDiscounts = itemAndOrderDiscounts.Where(d => !d.IsNonTaxReducingDiscount()).ToList();

        // Separate before-tax and after-tax product/order discounts
        var beforeTaxDiscounts = taxReducingDiscounts.Where(d => !IsAfterTaxDiscount(d)).ToList();
        var afterTaxDiscounts = taxReducingDiscounts.Where(d => IsAfterTaxDiscount(d)).ToList();

        // Process before-tax discount items first, capping cumulative linked discounts per line item
        // so stacked discounts on one item can never exceed its line total and spill onto other items.
        var remainingByLineId = productItems.ToDictionary(
            li => li.Id,
            li => Math.Max(0m, currencyService.Round(li.Amount * li.Quantity, currencyCode)));
        decimal totalDiscountAmount = 0;
        decimal beforeTaxDiscountOnly = 0;
        foreach (var discount in mixedLines == null ? beforeTaxDiscounts : [])
        {
            var discountAmount = discount.Amount; // Already negative for fixed amounts
            var (discountType, discountValue) = ExtractDiscountData(discount);
            var isLinked = !string.IsNullOrEmpty(discount.DependantLineItemSku) || discount.GetParentLineItemId().HasValue;

            if (isLinked)
            {
                var linkedItem = FindLinkedItemForDiscount(discount, productItems);
                if (linkedItem == null)
                {
                    continue;
                }

                var linkedTotal = currencyService.Round(linkedItem.Amount * linkedItem.Quantity, currencyCode);
                if (discountType == nameof(DiscountValueType.Percentage))
                {
                    discountAmount = -currencyService.Round(linkedTotal * (discountValue / 100m), currencyCode);
                }
                else if (discountType == nameof(DiscountValueType.Free))
                {
                    discountAmount = -linkedTotal;
                }

                var remaining = remainingByLineId.GetValueOrDefault(linkedItem.Id, 0m);
                var cappedAbs = Math.Min(Math.Abs(discountAmount), remaining);
                discountAmount = -cappedAbs;
                remainingByLineId[linkedItem.Id] = Math.Max(0m, remaining - cappedAbs);
            }
            else if (discountType == nameof(DiscountValueType.Percentage))
            {
                // Order-level percentage - calculate percentage of subtotal
                discountAmount = -currencyService.Round(subTotal * (discountValue / 100m), currencyCode);
            }
            else if (discountType == nameof(DiscountValueType.Free))
            {
                // Order-level free - full subtotal off (unusual but supported)
                discountAmount = -subTotal;
            }

            totalDiscountAmount += discountAmount; // discountAmount is negative
            beforeTaxDiscountOnly += discountAmount;
        }

        // Process after-tax discounts - these need reverse calculation
        // After-tax discounts are based on the after-tax total AFTER before-tax discounts are applied
        foreach (var discount in mixedLines == null ? afterTaxDiscounts : [])
        {
            // Calculate what the after-tax discount amount should be
            // Pass the current total before-tax discount so after-tax is calculated on the remaining amount
            var afterTaxDiscountAmount = CalculateAfterTaxDiscountAmount(
                discount, productItems, taxableItems, subTotal, totalDiscountAmount, currencyCode, parameters.PricesIncludeTax);

            // Determine which items this discount applies to for reverse calculation
            List<LineItem> applicableItems;
            if (!string.IsNullOrEmpty(discount.DependantLineItemSku) || discount.GetParentLineItemId().HasValue)
            {
                // Linked to specific product
                var linkedItem = FindLinkedItemForDiscount(discount, productItems);
                applicableItems = linkedItem != null && linkedItem.IsTaxable
                    ? [linkedItem]
                    : [];
            }
            else
            {
                // Order-level - applies to all taxable items
                applicableItems = taxableItems;
            }

            // Reverse-calculate the pre-tax discount amount.
            // When tax-exempt OR when catalog prices already include tax (gross mode), line amounts are already
            // on the same tax basis as the after-tax discount, so do not divide by (1 + taxRate).
            var preTaxDiscount = isTaxExempt || parameters.PricesIncludeTax
                ? afterTaxDiscountAmount
                : ReverseCalculatePreTaxDiscount(afterTaxDiscountAmount, applicableItems, currencyCode);

            // Cap at subtotal to prevent negative totals
            preTaxDiscount = Math.Min(preTaxDiscount, subTotal + totalDiscountAmount);

            totalDiscountAmount -= preTaxDiscount; // Subtract (makes it more negative)
        }

        if (mixedLines != null)
        {
            var undiscounted = mixedLines.SumWithTax(mixedLines.GetTotal, parameters.RoundingMode);
            var discounted = mixedLines.SumWithTax(mixedLines.GetDiscountedTotal, parameters.RoundingMode);
            totalDiscountAmount = discounted - undiscounted;

            // A provider's own tax on lines priced without it can differ by a rounding: charge what it returned.
            subTotal = undiscounted - discounted +
                       mixedLines.SumWithTax(mixedLines.GetDiscountedTotal, parameters.RoundingMode, parameters.ProviderTaxByLineItemId);
        }

        // Apply non-tax-reducing credits (IPriceAdjuster Amount < 0 && !IsTaxable) after taxable discounts
        foreach (var discount in nonTaxReducingDiscounts)
        {
            var credit = Math.Min(Math.Abs(discount.Amount), Math.Max(0m, subTotal + totalDiscountAmount));
            if (credit > 0m)
            {
                totalDiscountAmount -= credit;
            }
        }

        // Adjusted subtotal (discount is negative so we add it)
        var adjustedSubTotal = currencyService.Round(subTotal + totalDiscountAmount, currencyCode);
        adjustedSubTotal = Math.Max(0, adjustedSubTotal); // Ensure non-negative

        // Separate linked vs unlinked discounts for tax calculation (only before-tax discounts)
        var linkedDiscounts = beforeTaxDiscounts
            .Where(d => !string.IsNullOrEmpty(d.DependantLineItemSku) || d.GetParentLineItemId().HasValue)
            .ToList();
        var unlinkedBeforeTaxDiscountTotal = mixedLines != null
            ? 0m
            : CalculateUnlinkedDiscountTotal(beforeTaxDiscounts, subTotal, currencyCode);

        var afterTaxDiscountContributions = CalculateAfterTaxDiscountContributions(
            mixedLines == null ? afterTaxDiscounts : [], productItems, taxableItems, subTotal, beforeTaxDiscountOnly, currencyCode, parameters.PricesIncludeTax);

        var totalTaxableAmount = taxableItems.Sum(li =>
            currencyService.Round(li.Amount * li.Quantity, currencyCode));

        // Build input for centralized tax calculation service: include ALL product/custom/addon items
        // so order-level unlinked discounts pro-rate across both taxable and non-taxable items.
        var taxableItemsInput = productItems.Select(lineItem =>
        {
            var itemTotal = currencyService.Round(lineItem.Amount * lineItem.Quantity, currencyCode);
            var lineItemDiscount = mixedLines != null
                ? mixedLines.GetDiscountedTotal(lineItem) - mixedLines.GetTotal(lineItem)
                : CalculateLinkedDiscountForItem(linkedDiscounts, lineItem, currencyCode);
            afterTaxDiscountContributions.TryGetValue(lineItem.Id, out var afterTaxContribution);
            decimal? itemHomeRate = null;
            if (lineItem.TaxGroupId.HasValue &&
                parameters.HomeTaxRatesByGroup != null &&
                parameters.HomeTaxRatesByGroup.TryGetValue(lineItem.TaxGroupId.Value, out var mappedHomeRate))
            {
                itemHomeRate = mappedHomeRate;
            }

            var isItemTaxable = lineItem.LineItemType != LineItemType.GiftCard && lineItem.IsTaxable;
            return new TaxableItemWithDiscounts
            {
                Sku = lineItem.Sku,
                ItemTotal = itemTotal,
                TaxRate = isItemTaxable ? lineItem.TaxRate : 0m,
                IsTaxable = isItemTaxable,
                LinkedDiscount = lineItemDiscount,
                AfterTaxDiscountContribution = afterTaxContribution,
                Quantity = Math.Max(1, lineItem.Quantity),
                HomeTaxRate = isItemTaxable ? itemHomeRate : null,
                IsSurcharge = lineItem.IsPriceAdjustmentCharge(),
                PricesIncludeTax = lineItem.GetPricesIncludeTax(parameters.PricesIncludeTax)
            };
        }).ToList();

        // Extract payment fee line items (when not explicitly supplied via parameters)
        var paymentFeeItems = lineItems.Where(li => li.LineItemType == LineItemType.PaymentFee).ToList();
        var grossPaymentFee = parameters.PaymentFeeAmount.HasValue
            ? currencyService.Round(Math.Max(0m, parameters.PaymentFeeAmount.Value), currencyCode)
            : currencyService.Round(paymentFeeItems.Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity))), currencyCode);

        // Apply PaymentFeeReward discounts directly to the payment fee before computing payment-fee tax
        var rawPaymentFeeDiscount = paymentFeeDiscounts.Sum(d => Math.Abs(d.Amount));
        var paymentFeeDiscountApplied = grossPaymentFee > 0m && rawPaymentFeeDiscount > 0m
            ? currencyService.Round(Math.Min(rawPaymentFeeDiscount, grossPaymentFee), currencyCode)
            : 0m;
        var effectivePaymentFee = currencyService.Round(Math.Max(0m, grossPaymentFee - paymentFeeDiscountApplied), currencyCode);

        var isPaymentFeeTaxable = false;
        var paymentFeeTaxRate = 0m;
        if (!isTaxExempt && effectivePaymentFee > 0m)
        {
            if (parameters.PaymentFeeAmount.HasValue)
            {
                isPaymentFeeTaxable = parameters.IsPaymentFeeTaxable && parameters.PaymentFeeTaxRate > 0m;
                paymentFeeTaxRate = isPaymentFeeTaxable ? parameters.PaymentFeeTaxRate : 0m;
            }
            else if (paymentFeeItems.Count > 0)
            {
                var taxableFeeTotal = paymentFeeItems
                    .Where(li => li.IsTaxable && li.TaxRate > 0m)
                    .Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity)));
                if (taxableFeeTotal > 0m && grossPaymentFee > 0m)
                {
                    isPaymentFeeTaxable = true;
                    paymentFeeTaxRate = paymentFeeItems
                        .Where(li => li.IsTaxable && li.TaxRate > 0m)
                        .Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity)) * li.TaxRate) / grossPaymentFee;
                }
            }
        }

        // Calculate shipping discount (capped at gross shipping, never capped at product subtotal)
        var rawShippingDiscount = shippingDiscounts.Sum(d => Math.Abs(d.Amount));
        var shippingDiscountApplied = shippingAmount > 0m && rawShippingDiscount > 0m
            ? currencyService.Round(Math.Min(rawShippingDiscount, shippingAmount), currencyCode)
            : 0m;
        var netShippingAmount = shippingDiscountApplied > 0m
            ? currencyService.Round(Math.Max(0m, shippingAmount - shippingDiscountApplied), currencyCode)
            : shippingAmount;

        // Determine taxable shipping portion after any shipping discount (supports RatesIncludeTax providers)
        var taxableShippingBase = parameters.TaxableShippingAmount.HasValue
            ? Math.Clamp(currencyService.Round(parameters.TaxableShippingAmount.Value, currencyCode), 0m, Math.Max(0m, shippingAmount))
            : Math.Max(0m, shippingAmount);
        var netTaxableShippingAmount = shippingAmount > 0m && shippingDiscountApplied > 0m
            ? currencyService.Round(taxableShippingBase * (netShippingAmount / shippingAmount), currencyCode)
            : taxableShippingBase;

        // Use centralized tax calculation service (supports both NET exclusive and Gross tax-inclusive pricing)
        OrderTaxResult? orderTaxResult = null;
        if (!isTaxExempt || pricesIncludeTax || parameters.ShippingPricesIncludeTax)
        {
            orderTaxResult = taxCalculationService.CalculateOrderTax(
                new OrderTaxInput
                {
                    TaxableItems = taxableItemsInput,
                    UnlinkedBeforeTaxDiscountTotal = unlinkedBeforeTaxDiscountTotal,
                    TotalTaxableAmount = totalTaxableAmount,
                    ShippingAmount = netTaxableShippingAmount,
                    IsShippingTaxable = isShippingTaxable,
                    ShippingTaxRate = shippingTaxRate,
                    RoundingMode = parameters.RoundingMode,
                    PaymentFeeAmount = effectivePaymentFee,
                    IsPaymentFeeTaxable = isPaymentFeeTaxable,
                    PaymentFeeTaxRate = paymentFeeTaxRate,
                    PricesIncludeTax = pricesIncludeTax,
                    ShippingPricesIncludeTax = parameters.ShippingPricesIncludeTax,
                    EnableCrossBorderDynamicVat = parameters.EnableCrossBorderDynamicVat,
                    HomeTaxRate = parameters.HomeTaxRate,
                    IsTaxExempt = isTaxExempt
                },
                currencyCode);
        }

        var tax = isTaxExempt ? 0m : (orderTaxResult?.TotalTax ?? 0m);
        decimal total;
        decimal reconciledTax;
        var effectiveShippingForResult = shippingAmount;
        if (pricesIncludeTax || parameters.ShippingPricesIncludeTax)
        {
            var grossDelta = orderTaxResult?.GrossSubtotalAdjustment ?? 0m;
            if (mixedLines != null && isTaxExempt)
            {
                // Lines priced without tax: an exempt buyer does not pay the tax counted in the subtotal.
                grossDelta += mixedLines.Lines.Sum(mixedLines.GetDiscountedTotal) - mixedLines.SumWithTax(mixedLines.GetDiscountedTotal, parameters.RoundingMode, parameters.ProviderTaxByLineItemId);
            }
            var grossShippingDelta = orderTaxResult?.GrossShippingAdjustment ?? 0m;
            if (grossDelta != 0m)
            {
                adjustedSubTotal = currencyService.Round(Math.Max(0m, adjustedSubTotal + grossDelta), currencyCode);
            }
            if (grossShippingDelta != 0m)
            {
                netShippingAmount = currencyService.Round(Math.Max(0m, netShippingAmount + grossShippingDelta), currencyCode);
                effectiveShippingForResult = currencyService.Round(Math.Max(0m, shippingAmount + grossShippingDelta), currencyCode);
            }

            var exclusiveTaxToAdd = 0m;
            if (!isTaxExempt && orderTaxResult != null)
            {
                exclusiveTaxToAdd += pricesIncludeTax
                    ? orderTaxResult.PaymentFeeTax
                    : orderTaxResult.LineItemTax;

                if (!parameters.ShippingPricesIncludeTax)
                {
                    exclusiveTaxToAdd += orderTaxResult.ShippingTax;
                }
            }

            total = currencyService.Round(
                adjustedSubTotal + exclusiveTaxToAdd + netShippingAmount + effectivePaymentFee,
                currencyCode);
            reconciledTax = isTaxExempt ? 0m : currencyService.Round(tax, currencyCode);
        }
        else
        {
            total = currencyService.Round(adjustedSubTotal + tax + netShippingAmount + effectivePaymentFee, currencyCode);
            // Reconcile tax to ensure displayed values sum to total (prevents rounding discrepancies)
            // Total = AdjustedSubTotal + Tax + NetShipping + PaymentFee
            reconciledTax = isTaxExempt ? 0m : Math.Max(0, total - adjustedSubTotal - netShippingAmount - effectivePaymentFee);
        }

        // Cap product/order discount at subtotal; shipping and payment fee discounts are capped separately at their own bases
        var productDiscountAbsolute = currencyService.Round(Math.Min(Math.Abs(totalDiscountAmount), subTotal), currencyCode);
        var discountAbsolute = currencyService.Round(productDiscountAbsolute + shippingDiscountApplied + paymentFeeDiscountApplied, currencyCode);

        // Calculate effective shipping tax rate for display purposes (proportional mode)
        // Weight across all sellable items (non-taxable at 0%), using NET values under gross pricing.
        decimal? effectiveShippingTaxRate = null;
        if (!isTaxExempt && isShippingTaxable && !shippingTaxRate.HasValue && totalTaxableAmount > 0)
        {
            var totalWeight = taxableItemsInput.Sum(i =>
            {
                var netDivisorRate = i.IsTaxable ? Math.Max(0m, i.HomeTaxRate ?? i.TaxRate) : 0m;
                return i.PricesIncludeTax == true && netDivisorRate > 0m
                    ? Math.Max(0m, i.ItemTotal) / (1m + (netDivisorRate / 100m))
                    : Math.Max(0m, i.ItemTotal);
            });
            if (totalWeight > 0m)
            {
                var weightedSum = taxableItemsInput.Aggregate(0m, (sum, i) =>
                {
                    var rate = i.IsTaxable ? Math.Max(0m, i.TaxRate) : 0m;
                    var netDivisorRate = i.IsTaxable ? Math.Max(0m, i.HomeTaxRate ?? i.TaxRate) : 0m;
                    var weight = i.PricesIncludeTax == true && netDivisorRate > 0m
                        ? Math.Max(0m, i.ItemTotal) / (1m + (netDivisorRate / 100m))
                        : Math.Max(0m, i.ItemTotal);
                    return sum + (weight * rate);
                });
                effectiveShippingTaxRate = weightedSum / totalWeight;
            }
        }

        return new CalculateLineItemsResult
        {
            SubTotal = subTotal,
            Discount = discountAbsolute,
            AdjustedSubTotal = adjustedSubTotal,
            Tax = reconciledTax,
            Total = total,
            Shipping = effectiveShippingForResult,
            ShippingDiscount = shippingDiscountApplied,
            EffectiveShippingTaxRate = effectiveShippingTaxRate,
            PaymentFee = effectivePaymentFee,
            PaymentFeeDiscount = paymentFeeDiscountApplied
        };
    }

    /// <summary>
    /// Calculates the pre-tax discount contribution for each line item from after-tax discounts.
    /// Returns a dictionary mapping line item ID to the pre-tax discount amount for that item.
    /// </summary>
    private Dictionary<Guid, decimal> CalculateAfterTaxDiscountContributions(
        List<LineItem> afterTaxDiscounts,
        List<LineItem> productItems,
        List<LineItem> taxableItems,
        decimal subTotal,
        decimal beforeTaxDiscountTotal,
        string currencyCode,
        bool pricesIncludeTax = false)
    {
        var contributions = new Dictionary<Guid, decimal>();

        foreach (var discount in afterTaxDiscounts)
        {
            var afterTaxDiscountAmount = CalculateAfterTaxDiscountAmount(
                discount, productItems, taxableItems, subTotal, beforeTaxDiscountTotal, currencyCode, pricesIncludeTax);

            List<LineItem> applicableItems;
            if (!string.IsNullOrEmpty(discount.DependantLineItemSku) || discount.GetParentLineItemId().HasValue)
            {
                var linkedItem = FindLinkedItemForDiscount(discount, productItems);
                applicableItems = linkedItem != null && linkedItem.IsTaxable ? [linkedItem] : [];
            }
            else
            {
                applicableItems = taxableItems;
            }

            if (applicableItems.Count == 0)
            {
                continue;
            }

            // Calculate each item's after-tax value for pro-rating
            var itemsWithAfterTax = applicableItems.Select(li =>
            {
                var lineAmount = currencyService.Round(li.Amount * li.Quantity, currencyCode);
                var taxRate = li.TaxRate / 100m;
                return new
                {
                    LineItem = li,
                    PreTaxAmount = lineAmount,
                    TaxRate = taxRate,
                    AfterTaxAmount = pricesIncludeTax
                        ? lineAmount
                        : currencyService.Round(lineAmount * (1 + taxRate), currencyCode)
                };
            }).ToList();

            var totalAfterTax = itemsWithAfterTax.Sum(x => x.AfterTaxAmount);
            if (totalAfterTax <= 0)
            {
                continue;
            }

            foreach (var item in itemsWithAfterTax)
            {
                var proportion = item.AfterTaxAmount / totalAfterTax;
                var itemAfterTaxDiscount = currencyService.Round(
                    afterTaxDiscountAmount * proportion, currencyCode);
                var itemPreTaxDiscount = pricesIncludeTax
                    ? itemAfterTaxDiscount
                    : currencyService.Round(itemAfterTaxDiscount / (1 + item.TaxRate), currencyCode);

                contributions.TryAdd(item.LineItem.Id, 0m);
                contributions[item.LineItem.Id] += itemPreTaxDiscount;
            }
        }

        return contributions;
    }

    private decimal CalculateUnlinkedDiscountTotal(
        List<LineItem> discountItems,
        decimal subTotal,
        string currencyCode)
    {
        decimal total = 0;
        foreach (var discount in discountItems.Where(d => string.IsNullOrEmpty(d.DependantLineItemSku) && !d.GetParentLineItemId().HasValue))
        {
            var discountAmount = discount.Amount;
            var (discountType, discountValue) = ExtractDiscountData(discount);

            if (discountType == nameof(DiscountValueType.Percentage))
            {
                discountAmount = -currencyService.Round(subTotal * (discountValue / 100m), currencyCode);
            }
            else if (discountType == nameof(DiscountValueType.Free))
            {
                // Order-level free - full subtotal off
                discountAmount = -subTotal;
            }

            total += discountAmount;
        }
        return total;
    }

    private decimal CalculateLinkedDiscountForItem(
        List<LineItem> linkedDiscounts,
        LineItem lineItem,
        string currencyCode)
    {
        var itemTotal = currencyService.Round(lineItem.Amount * lineItem.Quantity, currencyCode);
        decimal total = 0;
        foreach (var discount in linkedDiscounts.Where(d => IsDiscountLinkedToItem(d, lineItem)))
        {
            var discountAmount = discount.Amount;
            var (discountType, discountValue) = ExtractDiscountData(discount);

            if (discountType == nameof(DiscountValueType.Percentage))
            {
                discountAmount = -currencyService.Round(itemTotal * (discountValue / 100m), currencyCode);
            }
            else if (discountType == nameof(DiscountValueType.Free))
            {
                // Free means 100% off the linked item
                discountAmount = -itemTotal;
            }

            total += discountAmount;
        }

        // Cap cumulative linked discounts at the item's line total so they cannot go below zero.
        return -Math.Min(Math.Abs(total), Math.Max(0m, itemTotal));
    }

    private static LineItem? FindLinkedItemForDiscount(LineItem discount, List<LineItem> productItems)
    {
        var parentLineItemId = discount.GetParentLineItemId();
        if (parentLineItemId.HasValue)
        {
            // ParentLineItemId is authoritative; do not fall back to a sibling line with the same SKU.
            return productItems.FirstOrDefault(p => p.Id == parentLineItemId.Value);
        }

        if (discount.OrderId.HasValue)
        {
            var byOrderAndSku = productItems.FirstOrDefault(p =>
                p.OrderId == discount.OrderId &&
                string.Equals(p.Sku, discount.DependantLineItemSku, StringComparison.OrdinalIgnoreCase));
            if (byOrderAndSku != null)
            {
                return byOrderAndSku;
            }
        }

        return productItems.FirstOrDefault(p =>
            string.Equals(p.Sku, discount.DependantLineItemSku, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsDiscountLinkedToItem(LineItem discount, LineItem lineItem)
    {
        var parentLineItemId = discount.GetParentLineItemId();
        if (parentLineItemId.HasValue)
        {
            return parentLineItemId.Value == lineItem.Id;
        }

        if (discount.OrderId.HasValue && lineItem.OrderId.HasValue && discount.OrderId.Value != lineItem.OrderId.Value)
        {
            return false;
        }

        return !string.IsNullOrEmpty(discount.DependantLineItemSku) &&
               string.Equals(discount.DependantLineItemSku, lineItem.Sku, StringComparison.OrdinalIgnoreCase);
    }

    public List<string> AddDiscountLineItem(AddDiscountLineItemParameters parameters)
    {
        var lineItems = parameters.LineItems;
        var amount = parameters.Amount;
        var discountValueType = parameters.DiscountValueType;
        var currencyCode = parameters.CurrencyCode;
        var linkedSku = parameters.LinkedSku;
        var name = parameters.Name;
        var reason = parameters.Reason;
        var extendedData = parameters.ExtendedData;

        List<string> errors = [];

        if (amount <= 0)
        {
            errors.Add("Discount amount must be greater than zero");
            return errors;
        }

        if (discountValueType == DiscountValueType.Percentage && amount > 100)
        {
            errors.Add("Percentage discount cannot exceed 100%");
            return errors;
        }

        // If linking to a parent line item or SKU, verify it exists
        if (parameters.ParentLineItemId.HasValue)
        {
            var linkedItem = lineItems.FirstOrDefault(li =>
                li.Id == parameters.ParentLineItemId.Value &&
                (li.LineItemType == LineItemType.Product || li.LineItemType == LineItemType.Custom || li.LineItemType == LineItemType.Addon));

            if (linkedItem == null)
            {
                errors.Add("Cannot link discount to line item '" + parameters.ParentLineItemId.Value + "' - item not found in line items");
                return errors;
            }
        }
        else if (!string.IsNullOrEmpty(linkedSku))
        {
            var linkedItem = lineItems.FirstOrDefault(li =>
                li.Sku == linkedSku &&
                (li.LineItemType == LineItemType.Product || li.LineItemType == LineItemType.Custom || li.LineItemType == LineItemType.Addon));

            if (linkedItem == null)
            {
                errors.Add("Cannot link discount to SKU '" + linkedSku + "' - item not found in line items");
                return errors;
            }
        }

        // Store as negative amount (amount is always the calculated money value)
        var storedAmount = -amount;

        var discountLineItem = lineItemFactory.CreateDiscountLineItem(
            name: name ?? (discountValueType == DiscountValueType.Percentage ? "Percentage discount" : discountValueType == DiscountValueType.Free ? "Free" : "Discount"),
            sku: $"DISCOUNT-{Guid.NewGuid():N}",
            amount: storedAmount,
            dependantLineItemSku: linkedSku,
            extendedData: new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.DiscountValueType] = discountValueType.ToString(),
                [Constants.ExtendedDataKeys.DiscountValue] = amount
            });

        if (parameters.ParentLineItemId.HasValue)
        {
            discountLineItem.SetParentLineItemId(parameters.ParentLineItemId.Value);
        }

        if (!string.IsNullOrEmpty(reason))
        {
            discountLineItem.ExtendedData[Constants.ExtendedDataKeys.Reason] = reason;
        }

        // Add any additional extended data
        if (extendedData != null)
        {
            foreach (var kvp in extendedData)
            {
                discountLineItem.ExtendedData[kvp.Key] = kvp.Value;
            }
        }

        lineItems.Add(discountLineItem);
        return errors;
    }

    public bool RemoveDiscountLineItem(List<LineItem> lineItems, Guid discountLineItemId)
    {
        var discount = lineItems.FirstOrDefault(li =>
            li.Id == discountLineItemId && li.LineItemType == LineItemType.Discount);

        if (discount == null)
        {
            return false;
        }

        lineItems.Remove(discount);
        return true;
    }

    /// <summary>
    /// Checks if a discount line item needs after-tax reverse calculation.
    /// Promotional discounts already pre-tax converted by DiscountEngine are skipped to avoid double division.
    /// </summary>
    private static bool IsAfterTaxDiscount(LineItem discount) => discount.NeedsAfterTaxReverseCalculation();

    /// <summary>
    /// Reverse-calculates the pre-tax discount amount from an after-tax discount.
    /// Pro-rates the discount across taxable items based on their after-tax contribution,
    /// then reverse-calculates each item's pre-tax portion.
    /// </summary>
    private decimal ReverseCalculatePreTaxDiscount(
        decimal afterTaxDiscountAmount,
        List<LineItem> taxableItems,
        string currencyCode)
    {
        if (afterTaxDiscountAmount <= 0 || !taxableItems.Any())
        {
            return 0;
        }

        // Calculate each item's after-tax value
        var itemsWithAfterTax = taxableItems.Select(li => new
        {
            LineItem = li,
            PreTaxAmount = currencyService.Round(li.Amount * li.Quantity, currencyCode),
            TaxRate = li.TaxRate / 100m,
            AfterTaxAmount = currencyService.Round(
                li.Amount * li.Quantity * (1 + li.TaxRate / 100m), currencyCode)
        }).ToList();

        var totalAfterTax = itemsWithAfterTax.Sum(x => x.AfterTaxAmount);

        if (totalAfterTax <= 0)
        {
            return 0;
        }

        decimal totalPreTaxDiscount = 0;

        foreach (var item in itemsWithAfterTax)
        {
            // Pro-rate by after-tax contribution
            var proportion = item.AfterTaxAmount / totalAfterTax;
            var itemAfterTaxDiscount = currencyService.Round(
                afterTaxDiscountAmount * proportion, currencyCode);

            // Reverse-calculate to pre-tax: preTaxDiscount = afterTaxDiscount / (1 + taxRate)
            var itemPreTaxDiscount = currencyService.Round(
                itemAfterTaxDiscount / (1 + item.TaxRate), currencyCode);

            totalPreTaxDiscount += itemPreTaxDiscount;
        }

        return totalPreTaxDiscount;
    }

    /// <summary>
    /// Extracts discount type and value from a discount line item's ExtendedData.
    /// Handles both direct values and JSON-serialized values from the database.
    /// </summary>
    private static (string? DiscountType, decimal DiscountValue) ExtractDiscountData(LineItem discount)
    {
        string? typeStr = null;
        decimal value = 0m;

        if (discount.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValueType, out var typeObj))
            typeStr = typeObj.UnwrapJsonElement()?.ToString();

        if (discount.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValue, out var valueObj))
        {
            try { value = Convert.ToDecimal(valueObj.UnwrapJsonElement(), CultureInfo.InvariantCulture); }
            catch { value = 0m; }
        }

        return (typeStr, value);
    }

    /// <summary>
    /// Calculates the after-tax discount amount for a given discount applied to after-tax total.
    /// Takes into account any before-tax discounts already applied.
    /// </summary>
    private decimal CalculateAfterTaxDiscountAmount(
        LineItem discount,
        List<LineItem> productItems,
        List<LineItem> taxableItems,
        decimal subTotal,
        decimal beforeTaxDiscountTotal,
        string currencyCode,
        bool pricesIncludeTax = false)
    {
        // Calculate the after-tax total for the items this discount applies to
        // Factor in before-tax discounts that have already been applied
        decimal afterTaxTotal;

        if (!string.IsNullOrEmpty(discount.DependantLineItemSku) || discount.GetParentLineItemId().HasValue)
        {
            // Linked to specific product - use the original item amount
            // (linked before-tax discounts would be handled separately)
            var linkedItem = FindLinkedItemForDiscount(discount, productItems);
            if (linkedItem == null) return 0;

            var itemTotal = currencyService.Round(linkedItem.Amount * linkedItem.Quantity, currencyCode);
            afterTaxTotal = pricesIncludeTax
                ? itemTotal
                : currencyService.Round(itemTotal * (1 + linkedItem.TaxRate / 100m), currencyCode);
        }
        else
        {
            // Order-level - calculate after-tax total based on adjusted subtotal
            // The before-tax discount reduces the base that we calculate after-tax on
            var taxableSubTotal = taxableItems.Sum(li =>
                currencyService.Round(li.Amount * li.Quantity, currencyCode));

            if (taxableSubTotal <= 0) return 0;

            // Pro-rate the before-tax discount across taxable items
            // beforeTaxDiscountTotal is negative, so we add it to get the adjusted amount
            var adjustedTaxableSubTotal = Math.Max(0, taxableSubTotal + beforeTaxDiscountTotal);

            if (pricesIncludeTax)
            {
                afterTaxTotal = adjustedTaxableSubTotal;
            }
            else
            {
                // Calculate weighted average tax rate for the taxable items
                var weightedTaxRate = taxableItems.Sum(li =>
                {
                    var itemAmount = currencyService.Round(li.Amount * li.Quantity, currencyCode);
                    var weight = itemAmount / taxableSubTotal;
                    return weight * (li.TaxRate / 100m);
                });

                // Calculate after-tax total on the adjusted (post-before-tax-discount) amount
                afterTaxTotal = currencyService.Round(adjustedTaxableSubTotal * (1 + weightedTaxRate), currencyCode);
            }
        }

        // Now calculate the discount amount based on the after-tax total
        var (discountType, discountValue) = ExtractDiscountData(discount);

        if (discountType == nameof(DiscountValueType.Percentage))
        {
            return currencyService.Round(afterTaxTotal * (discountValue / 100m), currencyCode);
        }
        else if (discountType == nameof(DiscountValueType.FixedAmount))
        {
            // For fixed amount, the discount.Amount already contains the after-tax amount
            return Math.Abs(discount.Amount);
        }
        else if (discountType == nameof(DiscountValueType.Free))
        {
            // Free = 100% off after tax
            return afterTaxTotal;
        }

        return Math.Abs(discount.Amount);
    }
}

