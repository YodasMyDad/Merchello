using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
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
            newLineItem.Quantity += sameLineItem.Quantity;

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
            return string.Equals(existingSignature, newSignature, StringComparison.Ordinal);
        }

        return true;
    }

    public CalculateLineItemsResult CalculateFromLineItems(CalculateLineItemsParameters parameters)
    {
        var lineItems = parameters.LineItems;
        var shippingAmount = parameters.ShippingAmount;
        var currencyCode = parameters.CurrencyCode;
        var isShippingTaxable = parameters.IsShippingTaxable;
        var shippingTaxRate = parameters.ShippingTaxRate;

        // Separate product/custom items from discount items
        var productItems = lineItems.Where(li =>
            li.LineItemType == LineItemType.Product ||
            li.LineItemType == LineItemType.Custom ||
            li.LineItemType == LineItemType.Addon).ToList();

        var discountItems = lineItems.Where(li => li.LineItemType == LineItemType.Discount).ToList();

        // Separate shipping discounts (FreeShipping) from product/order discounts so shipping discounts
        // reduce shipping cost & shipping tax rather than product subtotal / product tax.
        var shippingDiscounts = discountItems.Where(d => d.IsShippingDiscount()).ToList();
        var itemAndOrderDiscounts = discountItems.Where(d => !d.IsShippingDiscount()).ToList();

        // Calculate subtotal from products/custom items
        var subTotal = productItems.Sum(li =>
            currencyService.Round(li.Amount * li.Quantity, currencyCode));

        // Get taxable items (needed for after-tax discount calculations)
        var taxableItems = productItems.Where(li => li.IsTaxable).ToList();

        // Separate before-tax and after-tax product/order discounts
        var beforeTaxDiscounts = itemAndOrderDiscounts.Where(d => !IsAfterTaxDiscount(d)).ToList();
        var afterTaxDiscounts = itemAndOrderDiscounts.Where(d => IsAfterTaxDiscount(d)).ToList();

        // Process before-tax discount items first
        decimal totalDiscountAmount = 0;
        foreach (var discount in beforeTaxDiscounts)
        {
            var discountAmount = discount.Amount; // Already negative for fixed amounts
            var (discountType, discountValue) = ExtractDiscountData(discount);

            if (discountType == nameof(DiscountValueType.Percentage))
            {
                // Calculate percentage of relevant base
                if (!string.IsNullOrEmpty(discount.DependantLineItemSku))
                {
                    // Linked to specific product - calculate percentage of that product's total
                    var linkedItem = FindLinkedItemForDiscount(discount, productItems);
                    if (linkedItem != null)
                    {
                        var linkedTotal = currencyService.Round(linkedItem.Amount * linkedItem.Quantity, currencyCode);
                        discountAmount = -currencyService.Round(linkedTotal * (discountValue / 100m), currencyCode);
                    }
                }
                else
                {
                    // Order-level percentage - calculate percentage of subtotal
                    discountAmount = -currencyService.Round(subTotal * (discountValue / 100m), currencyCode);
                }
            }
            else if (discountType == nameof(DiscountValueType.Free))
            {
                // Free means 100% off the linked item
                if (!string.IsNullOrEmpty(discount.DependantLineItemSku))
                {
                    var linkedItem = FindLinkedItemForDiscount(discount, productItems);
                    if (linkedItem != null)
                    {
                        var linkedTotal = currencyService.Round(linkedItem.Amount * linkedItem.Quantity, currencyCode);
                        discountAmount = -linkedTotal;
                    }
                }
                else
                {
                    // Order-level free - full subtotal off (unusual but supported)
                    discountAmount = -subTotal;
                }
            }

            totalDiscountAmount += discountAmount; // discountAmount is negative
        }

        // Process after-tax discounts - these need reverse calculation
        // After-tax discounts are based on the after-tax total AFTER before-tax discounts are applied
        foreach (var discount in afterTaxDiscounts)
        {
            // Calculate what the after-tax discount amount should be
            // Pass the current total before-tax discount so after-tax is calculated on the remaining amount
            var afterTaxDiscountAmount = CalculateAfterTaxDiscountAmount(
                discount, productItems, taxableItems, subTotal, totalDiscountAmount, currencyCode);

            // Determine which items this discount applies to for reverse calculation
            List<LineItem> applicableItems;
            if (!string.IsNullOrEmpty(discount.DependantLineItemSku))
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

            // Reverse-calculate the pre-tax discount amount
            var preTaxDiscount = ReverseCalculatePreTaxDiscount(
                afterTaxDiscountAmount, applicableItems, currencyCode);

            // Cap at subtotal to prevent negative totals
            preTaxDiscount = Math.Min(preTaxDiscount, subTotal + totalDiscountAmount);

            totalDiscountAmount -= preTaxDiscount; // Subtract (makes it more negative)
        }

        // Adjusted subtotal (discount is negative so we add it)
        var adjustedSubTotal = currencyService.Round(subTotal + totalDiscountAmount, currencyCode);
        adjustedSubTotal = Math.Max(0, adjustedSubTotal); // Ensure non-negative

        // Separate linked vs unlinked discounts for tax calculation (only before-tax discounts)
        var linkedDiscounts = beforeTaxDiscounts.Where(d => !string.IsNullOrEmpty(d.DependantLineItemSku)).ToList();
        var unlinkedBeforeTaxDiscountTotal = CalculateUnlinkedDiscountTotal(beforeTaxDiscounts, subTotal, currencyCode);

        // Calculate after-tax discount contribution per item for tax calculation
        // Use the before-tax discount total that was calculated earlier
        var beforeTaxDiscountOnly = beforeTaxDiscounts.Sum(d =>
        {
            // Recalculate before-tax discount amounts (same logic as above)
            var discountAmount = d.Amount;
            var (discountType, discountValue) = ExtractDiscountData(d);

            if (discountType == nameof(DiscountValueType.Percentage))
            {
                if (!string.IsNullOrEmpty(d.DependantLineItemSku))
                {
                    var linkedItem = FindLinkedItemForDiscount(d, productItems);
                    if (linkedItem != null)
                    {
                        var linkedTotal = currencyService.Round(linkedItem.Amount * linkedItem.Quantity, currencyCode);
                        discountAmount = -currencyService.Round(linkedTotal * (discountValue / 100m), currencyCode);
                    }
                }
                else
                {
                    discountAmount = -currencyService.Round(subTotal * (discountValue / 100m), currencyCode);
                }
            }
            else if (discountType == nameof(DiscountValueType.Free))
            {
                if (!string.IsNullOrEmpty(d.DependantLineItemSku))
                {
                    var linkedItem = FindLinkedItemForDiscount(d, productItems);
                    if (linkedItem != null)
                    {
                        discountAmount = -currencyService.Round(linkedItem.Amount * linkedItem.Quantity, currencyCode);
                    }
                }
                else
                {
                    discountAmount = -subTotal;
                }
            }

            return discountAmount;
        });

        var afterTaxDiscountContributions = CalculateAfterTaxDiscountContributions(
            afterTaxDiscounts, productItems, taxableItems, subTotal, beforeTaxDiscountOnly, currencyCode);

        var totalTaxableAmount = taxableItems.Sum(li =>
            currencyService.Round(li.Amount * li.Quantity, currencyCode));

        // Build input for centralized tax calculation service
        var taxableItemsInput = taxableItems.Select(lineItem =>
        {
            var itemTotal = currencyService.Round(lineItem.Amount * lineItem.Quantity, currencyCode);
            var lineItemDiscount = CalculateLinkedDiscountForItem(linkedDiscounts, lineItem, currencyCode);
            afterTaxDiscountContributions.TryGetValue(lineItem.Id, out var afterTaxContribution);

            return new TaxableItemWithDiscounts
            {
                Sku = lineItem.Sku,
                ItemTotal = itemTotal,
                TaxRate = lineItem.TaxRate,
                LinkedDiscount = lineItemDiscount,
                AfterTaxDiscountContribution = afterTaxContribution
            };
        }).ToList();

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
            ? Math.Clamp(parameters.TaxableShippingAmount.Value, 0m, Math.Max(0m, shippingAmount))
            : Math.Max(0m, shippingAmount);
        var netTaxableShippingAmount = shippingAmount > 0m && shippingDiscountApplied > 0m
            ? currencyService.Round(taxableShippingBase * (netShippingAmount / shippingAmount), currencyCode)
            : taxableShippingBase;

        // Use centralized tax calculation service
        var taxResult = taxCalculationService.CalculateOrderTax(
            new OrderTaxInput
            {
                TaxableItems = taxableItemsInput,
                UnlinkedBeforeTaxDiscountTotal = unlinkedBeforeTaxDiscountTotal,
                TotalTaxableAmount = totalTaxableAmount,
                ShippingAmount = netTaxableShippingAmount,
                IsShippingTaxable = isShippingTaxable,
                ShippingTaxRate = shippingTaxRate
            },
            currencyCode);

        var tax = taxResult.TotalTax;

        var total = currencyService.Round(adjustedSubTotal + tax + netShippingAmount, currencyCode);
        // Cap product/order discount at subtotal; shipping discount is capped separately at gross shipping
        var productDiscountAbsolute = currencyService.Round(Math.Min(Math.Abs(totalDiscountAmount), subTotal), currencyCode);
        var discountAbsolute = currencyService.Round(productDiscountAbsolute + shippingDiscountApplied, currencyCode);

        // Reconcile tax to ensure displayed values sum to total (prevents rounding discrepancies)
        // Total = AdjustedSubTotal + Tax + NetShipping (equivalently SubTotal - Discount + Tax + GrossShipping)
        var reconciledTax = Math.Max(0, total - adjustedSubTotal - netShippingAmount);

        // Calculate effective shipping tax rate for display purposes (proportional mode)
        // This is the weighted average of line item tax rates, used when ShippingTaxRate is null
        decimal? effectiveShippingTaxRate = null;
        if (isShippingTaxable && !shippingTaxRate.HasValue && totalTaxableAmount > 0)
        {
            var weightedSum = taxableItemsInput.Aggregate(0m, (sum, i) => sum + (i.ItemTotal * i.TaxRate));
            effectiveShippingTaxRate = weightedSum / totalTaxableAmount;
        }

        return new CalculateLineItemsResult
        {
            SubTotal = subTotal,
            Discount = discountAbsolute,
            AdjustedSubTotal = adjustedSubTotal,
            Tax = reconciledTax,
            Total = total,
            Shipping = shippingAmount,
            ShippingDiscount = shippingDiscountApplied,
            EffectiveShippingTaxRate = effectiveShippingTaxRate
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
        string currencyCode)
    {
        var contributions = new Dictionary<Guid, decimal>();

        foreach (var discount in afterTaxDiscounts)
        {
            var afterTaxDiscountAmount = CalculateAfterTaxDiscountAmount(
                discount, productItems, taxableItems, subTotal, beforeTaxDiscountTotal, currencyCode);

            List<LineItem> applicableItems;
            if (!string.IsNullOrEmpty(discount.DependantLineItemSku))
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
            var itemsWithAfterTax = applicableItems.Select(li => new
            {
                LineItem = li,
                PreTaxAmount = currencyService.Round(li.Amount * li.Quantity, currencyCode),
                TaxRate = li.TaxRate / 100m,
                AfterTaxAmount = currencyService.Round(
                    li.Amount * li.Quantity * (1 + (li.TaxRate / 100m)), currencyCode)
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
                var itemPreTaxDiscount = currencyService.Round(
                    itemAfterTaxDiscount / (1 + item.TaxRate), currencyCode);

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
        foreach (var discount in discountItems.Where(d => string.IsNullOrEmpty(d.DependantLineItemSku)))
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
        decimal total = 0;
        foreach (var discount in linkedDiscounts.Where(d => IsDiscountLinkedToItem(d, lineItem)))
        {
            var discountAmount = discount.Amount;
            var (discountType, discountValue) = ExtractDiscountData(discount);

            if (discountType == nameof(DiscountValueType.Percentage))
            {
                var itemTotal = currencyService.Round(lineItem.Amount * lineItem.Quantity, currencyCode);
                discountAmount = -currencyService.Round(itemTotal * (discountValue / 100m), currencyCode);
            }
            else if (discountType == nameof(DiscountValueType.Free))
            {
                // Free means 100% off the linked item
                var itemTotal = currencyService.Round(lineItem.Amount * lineItem.Quantity, currencyCode);
                discountAmount = -itemTotal;
            }

            total += discountAmount;
        }
        return total;
    }

    private static LineItem? FindLinkedItemForDiscount(LineItem discount, List<LineItem> productItems)
    {
        var parentLineItemId = discount.GetParentLineItemId();
        if (parentLineItemId.HasValue)
        {
            var byParentId = productItems.FirstOrDefault(p => p.Id == parentLineItemId.Value);
            if (byParentId != null)
            {
                return byParentId;
            }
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

        // If linking to a SKU, verify it exists
        if (!string.IsNullOrEmpty(linkedSku))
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
        string currencyCode)
    {
        // Calculate the after-tax total for the items this discount applies to
        // Factor in before-tax discounts that have already been applied
        decimal afterTaxTotal;

        if (!string.IsNullOrEmpty(discount.DependantLineItemSku))
        {
            // Linked to specific product - use the original item amount
            // (linked before-tax discounts would be handled separately)
            var linkedItem = FindLinkedItemForDiscount(discount, productItems);
            if (linkedItem == null) return 0;

            var itemTotal = currencyService.Round(linkedItem.Amount * linkedItem.Quantity, currencyCode);
            afterTaxTotal = currencyService.Round(itemTotal * (1 + linkedItem.TaxRate / 100m), currencyCode);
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

