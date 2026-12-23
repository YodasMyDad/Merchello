using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;

namespace Merchello.Core.Tax.Services;

/// <summary>
/// Centralized tax calculation service that provides consistent tax calculation
/// across the application with proper discount pro-rating and rounding.
/// </summary>
public class TaxCalculationService(ICurrencyService currencyService) : ITaxCalculationService
{
    /// <inheritdoc />
    public OrderTaxResult CalculateOrderTax(OrderTaxInput input, string currencyCode)
    {
        if (input.PricesIncludeTax || input.ShippingPricesIncludeTax || input.TaxableItems.Any(i => i.PricesIncludeTax == true))
        {
            return CalculateGrossOrderTax(input, currencyCode);
        }

        if (input.IsTaxExempt)
        {
            return new OrderTaxResult
            {
                TotalTax = 0m,
                LineItemTax = 0m,
                ShippingTax = 0m,
                PaymentFeeTax = 0m,
                GrossSubtotalAdjustment = 0m,
                PricesIncludedTax = false
            };
        }

        decimal lineItemTax = 0m;
        decimal rawLineItemTax = 0m;
        decimal paymentFeeTax = 0m;
        var roundingMode = input.RoundingMode;

        // Pro-rate unlinked before-tax order discounts across post-linked-discount remaining amounts
        // for ALL eligible items (taxable and non-taxable) so order discounts do not shift 100% onto taxable lines.
        var totalRemainingAll = input.TaxableItems.Sum(i => Math.Max(0m, i.ItemTotal + i.LinkedDiscount));

        foreach (var item in input.TaxableItems)
        {
            // Start with remaining amount after linked discount (linked discount is negative)
            var remainingAfterLinked = Math.Max(0m, item.ItemTotal + item.LinkedDiscount);
            var taxableAmount = remainingAfterLinked;

            // Pro-rate unlinked before-tax discounts across all remaining items
            if (input.UnlinkedBeforeTaxDiscountTotal < 0 && totalRemainingAll > 0 && remainingAfterLinked > 0)
            {
                var proportion = remainingAfterLinked / totalRemainingAll;
                var proRatedDiscount = currencyService.Round(
                    input.UnlinkedBeforeTaxDiscountTotal * proportion, currencyCode);
                taxableAmount += proRatedDiscount; // proRatedDiscount is negative
            }

            // Subtract after-tax discount contribution (pre-tax equivalent)
            taxableAmount -= item.AfterTaxDiscountContribution;

            // Ensure non-negative
            taxableAmount = Math.Max(0m, taxableAmount);

            // Calculate tax only for taxable items with positive taxable amounts and positive tax rates
            if (item.IsTaxable && taxableAmount > 0m && item.TaxRate > 0m)
            {
                var unroundedLineTax = taxableAmount * (item.TaxRate / 100m);
                rawLineItemTax += unroundedLineTax;

                lineItemTax += roundingMode switch
                {
                    OrderRoundingMode.Unit when item.Quantity > 1 =>
                        currencyService.Round(
                            currencyService.Round((taxableAmount / item.Quantity) * (item.TaxRate / 100m), currencyCode) * item.Quantity,
                            currencyCode),
                    OrderRoundingMode.Total => unroundedLineTax,
                    _ => currencyService.Round(unroundedLineTax, currencyCode)
                };
            }
        }

        // Calculate payment method fee tax if applicable
        if (input.IsPaymentFeeTaxable && input.PaymentFeeAmount > 0m && input.PaymentFeeTaxRate > 0m)
        {
            var rawFeeTax = input.PaymentFeeAmount * (input.PaymentFeeTaxRate / 100m);
            rawLineItemTax += rawFeeTax;
            var feeTax = roundingMode == OrderRoundingMode.Total
                ? rawFeeTax
                : currencyService.Round(rawFeeTax, currencyCode);
            lineItemTax += feeTax;
            paymentFeeTax = currencyService.Round(rawFeeTax, currencyCode);
        }

        // Calculate shipping tax if applicable
        decimal shippingTax = 0m;
        decimal rawShippingTax = 0m;
        if (input.IsShippingTaxable && input.ShippingAmount > 0)
        {
            if (input.ShippingTaxRate.HasValue)
            {
                if (input.ShippingTaxRate.Value > 0m)
                {
                    // Use the configured shipping tax rate (from regional override or shipping tax group)
                    rawShippingTax = input.ShippingAmount * (input.ShippingTaxRate.Value / 100m);
                    shippingTax = roundingMode == OrderRoundingMode.Total
                        ? rawShippingTax
                        : currencyService.Round(rawShippingTax, currencyCode);
                }
            }
            else
            {
                // ShippingTaxRate is null - use weighted average across all sellable line items (non-taxable weighted at 0%)
                // This is EU/UK VAT compliant for mixed taxable/non-taxable/multi-rate orders
                // Important: Use pre-discount item totals and rates so discounts don't affect shipping tax
                var totalItemAmount = input.TaxableItems.Sum(i => Math.Max(0m, i.ItemTotal));
                if (totalItemAmount > 0m)
                {
                    // Calculate weighted average tax rate from item rates (not affected by discounts)
                    var weightedTaxRate = input.TaxableItems.Sum(i =>
                        Math.Max(0m, i.ItemTotal) * (i.IsTaxable ? Math.Max(0m, i.TaxRate) : 0m)) / totalItemAmount;
                    if (weightedTaxRate > 0m)
                    {
                        rawShippingTax = input.ShippingAmount * (weightedTaxRate / 100m);
                        shippingTax = roundingMode == OrderRoundingMode.Total
                            ? rawShippingTax
                            : currencyService.Round(rawShippingTax, currencyCode);
                    }
                }
            }
        }

        if (roundingMode == OrderRoundingMode.Total)
        {
            var roundedTotal = currencyService.Round(rawLineItemTax + rawShippingTax, currencyCode);
            var roundedShipping = currencyService.Round(rawShippingTax, currencyCode);
            var roundedLines = Math.Max(0m, roundedTotal - roundedShipping);
            return new OrderTaxResult
            {
                TotalTax = roundedTotal,
                LineItemTax = roundedLines,
                ShippingTax = roundedShipping,
                PaymentFeeTax = paymentFeeTax,
                GrossSubtotalAdjustment = 0m,
                PricesIncludedTax = false
            };
        }

        return new OrderTaxResult
        {
            TotalTax = currencyService.Round(lineItemTax + shippingTax, currencyCode),
            LineItemTax = currencyService.Round(lineItemTax, currencyCode),
            ShippingTax = shippingTax,
            PaymentFeeTax = paymentFeeTax,
            GrossSubtotalAdjustment = 0m,
            PricesIncludedTax = false
        };
    }

    private OrderTaxResult CalculateGrossOrderTax(OrderTaxInput input, string currencyCode)
    {
        decimal lineItemTax = 0m;
        decimal rawLineItemTax = 0m;
        decimal paymentFeeTax = 0m;
        decimal grossSubtotalAdjustment = 0m;
        decimal grossShippingAdjustment = 0m;
        decimal dynamicVatTotalRawBaseNet = 0m;
        decimal dynamicVatTotalEffectiveGross = 0m;
        decimal dynamicVatTotalRawDestTax = 0m;
        decimal addedLineItemTax = 0m;
        var roundingMode = input.RoundingMode;

        // An order with both kinds of price counts as tax inclusive, and so do its order discounts.
        var isMixed = input.TaxableItems.Any(i => IncludesTax(i, input) != input.PricesIncludeTax);

        var totalRemainingAll = input.TaxableItems.Sum(i => WithTax(i, Math.Max(0m, i.ItemTotal + i.LinkedDiscount)));

        foreach (var item in input.TaxableItems)
        {
            var remainingAfterLinked = Math.Max(0m, item.ItemTotal + item.LinkedDiscount);
            var effectiveAmount = remainingAfterLinked;

            if (input.UnlinkedBeforeTaxDiscountTotal < 0 && totalRemainingAll > 0 && remainingAfterLinked > 0)
            {
                var proportion = WithTax(item, remainingAfterLinked) / totalRemainingAll;
                var proRatedDiscount = currencyService.Round(
                    WithoutAddedTax(item, input.UnlinkedBeforeTaxDiscountTotal * proportion), currencyCode);
                effectiveAmount += proRatedDiscount;
            }

            effectiveAmount = Math.Max(0m, effectiveAmount - item.AfterTaxDiscountContribution);

            if (!IncludesTax(item, input))
            {
                // This item is NET: shipping or other items are tax-inclusive
                if (!input.IsTaxExempt && item.IsTaxable && effectiveAmount > 0m && item.TaxRate > 0m)
                {
                    rawLineItemTax += effectiveAmount * (item.TaxRate / 100m);
                    var lineTax = MixedTaxBasisLines.CalculateAddedTax(
                        effectiveAmount, item.Quantity, item.TaxRate, roundingMode, currencyService, currencyCode);
                    lineItemTax += lineTax;
                    addedLineItemTax += lineTax;
                }

                continue;
            }

            if (!item.IsTaxable || effectiveAmount <= 0m)
            {
                continue;
            }

            if (input.IsTaxExempt)
            {
                // B2B Tax-Exempt under gross pricing: strip embedded home VAT so buyer pays true NET.
                // Never let shipping HomeTaxRate == 0m (NotTaxed home shipping) short-circuit item.TaxRate fallback.
                var homeRate = item.HomeTaxRate ?? (input.HomeTaxRate is > 0m ? input.HomeTaxRate.Value : item.TaxRate);
                if (homeRate > 0m)
                {
                    var net = roundingMode == OrderRoundingMode.Unit && item.Quantity > 1
                        ? currencyService.Round(currencyService.Round((effectiveAmount / item.Quantity) / (1m + (homeRate / 100m)), currencyCode) * item.Quantity, currencyCode)
                        : currencyService.Round(effectiveAmount / (1m + (homeRate / 100m)), currencyCode);
                    var strippedVat = Math.Max(0m, effectiveAmount - net);
                    grossSubtotalAdjustment -= strippedVat;
                }

                continue;
            }

            var destinationRate = Math.Max(0m, item.TaxRate);
            var embeddedHomeRate = item.HomeTaxRate ?? (input.HomeTaxRate is > 0m ? input.HomeTaxRate : null);

            if (input.EnableCrossBorderDynamicVat &&
                embeddedHomeRate.HasValue &&
                embeddedHomeRate.Value > 0m &&
                embeddedHomeRate.Value != destinationRate)
            {
                // Cross-border dynamic VAT: strip home VAT to base NET, then apply destination VAT
                var baseNetUnrounded = effectiveAmount / (1m + (embeddedHomeRate.Value / 100m));
                var destTaxUnrounded = baseNetUnrounded * (destinationRate / 100m);
                rawLineItemTax += destTaxUnrounded;

                if (roundingMode == OrderRoundingMode.Unit && item.Quantity > 1)
                {
                    var unitBaseNet = currencyService.Round((effectiveAmount / item.Quantity) / (1m + (embeddedHomeRate.Value / 100m)), currencyCode);
                    var unitDestTax = destinationRate > 0m
                        ? currencyService.Round(unitBaseNet * (destinationRate / 100m), currencyCode)
                        : 0m;
                    var lineBaseNet = currencyService.Round(unitBaseNet * item.Quantity, currencyCode);
                    var lineDestTax = currencyService.Round(unitDestTax * item.Quantity, currencyCode);
                    var adjustedGross = currencyService.Round(lineBaseNet + lineDestTax, currencyCode);
                    grossSubtotalAdjustment += adjustedGross - effectiveAmount;
                    lineItemTax += lineDestTax;
                }
                else if (roundingMode == OrderRoundingMode.Total)
                {
                    dynamicVatTotalRawBaseNet += baseNetUnrounded;
                    dynamicVatTotalEffectiveGross += effectiveAmount;
                    dynamicVatTotalRawDestTax += destTaxUnrounded;
                    lineItemTax += destTaxUnrounded;
                }
                else
                {
                    var baseNet = currencyService.Round(baseNetUnrounded, currencyCode);
                    var destTax = destinationRate > 0m
                        ? currencyService.Round(destTaxUnrounded, currencyCode)
                        : 0m;
                    var adjustedGross = currencyService.Round(baseNet + destTax, currencyCode);
                    grossSubtotalAdjustment += adjustedGross - effectiveAmount;
                    lineItemTax += destTax;
                }
                continue;
            }

            if (destinationRate > 0m)
            {
                // Standard domestic gross back-out: net = Round(gross / (1 + rate)), tax = gross - net
                var rawBackedOut = effectiveAmount - (effectiveAmount / (1m + (destinationRate / 100m)));
                rawLineItemTax += rawBackedOut;

                var backedOutLineTax = roundingMode switch
                {
                    OrderRoundingMode.Unit when item.Quantity > 1 =>
                        CalculateUnitGrossBackOutTax(effectiveAmount, item.Quantity, destinationRate, currencyCode),
                    OrderRoundingMode.Total => rawBackedOut,
                    _ => Math.Max(0m, effectiveAmount - currencyService.Round(effectiveAmount / (1m + (destinationRate / 100m)), currencyCode))
                };

                lineItemTax += backedOutLineTax;
            }
        }

        // Payment method fee tax (payment fees remain NET-exclusive unless exempt)
        if (!input.IsTaxExempt && input.IsPaymentFeeTaxable && input.PaymentFeeAmount > 0m && input.PaymentFeeTaxRate > 0m)
        {
            var rawFeeTax = input.PaymentFeeAmount * (input.PaymentFeeTaxRate / 100m);
            rawLineItemTax += rawFeeTax;
            var feeTax = roundingMode == OrderRoundingMode.Total
                ? rawFeeTax
                : currencyService.Round(rawFeeTax, currencyCode);
            lineItemTax += feeTax;
            paymentFeeTax = currencyService.Round(rawFeeTax, currencyCode);
        }

        // Shipping tax (supports both gross-inclusive shipping back-out, B2B tax-exempt embedded VAT stripping, and exclusive shipping tax)
        decimal shippingTax = 0m;
        decimal rawShippingTax = 0m;
        if (input.IsTaxExempt && input.ShippingPricesIncludeTax && input.ShippingAmount > 0m)
        {
            // Strip embedded home VAT from gross shipping for B2B tax-exempt customers.
            // Honor explicit HomeTaxRate == 0m (NotTaxed home shipping) without falling through to item rates.
            decimal shippingHomeRate;
            if (input.HomeTaxRate.HasValue)
            {
                shippingHomeRate = Math.Max(0m, input.HomeTaxRate.Value);
            }
            else if (input.ShippingTaxRate is > 0m)
            {
                shippingHomeRate = input.ShippingTaxRate.Value;
            }
            else
            {
                shippingHomeRate = CalculateProportionalHomeShippingRate(input);
            }

            if (shippingHomeRate > 0m)
            {
                var netShipping = currencyService.Round(input.ShippingAmount / (1m + (shippingHomeRate / 100m)), currencyCode);
                grossShippingAdjustment -= Math.Max(0m, input.ShippingAmount - netShipping);
            }
        }
        else if (!input.IsTaxExempt && input.ShippingPricesIncludeTax && input.EnableCrossBorderDynamicVat && input.ShippingAmount > 0m)
        {
            var shippingHomeRate = input.HomeTaxRate.HasValue
                ? Math.Max(0m, input.HomeTaxRate.Value)
                : CalculateProportionalHomeShippingRate(input);

            decimal destShippingRate = 0m;
            if (input.IsShippingTaxable)
            {
                if (input.ShippingTaxRate.HasValue)
                {
                    destShippingRate = Math.Max(0m, input.ShippingTaxRate.Value);
                }
                else
                {
                    var allItemsForShipping = input.TaxableItems;
                    var totalWeight = allItemsForShipping.Sum(i =>
                    {
                        var netDivisorRate = i.IsTaxable ? Math.Max(0m, i.HomeTaxRate ?? i.TaxRate) : 0m;
                        return IncludesTax(i, input) && netDivisorRate > 0m
                            ? Math.Max(0m, i.ItemTotal) / (1m + (netDivisorRate / 100m))
                            : Math.Max(0m, i.ItemTotal);
                    });
                    if (totalWeight > 0m)
                    {
                        destShippingRate = allItemsForShipping.Sum(i =>
                        {
                            var rate = i.IsTaxable ? Math.Max(0m, i.TaxRate) : 0m;
                            var netDivisorRate = i.IsTaxable ? Math.Max(0m, i.HomeTaxRate ?? i.TaxRate) : 0m;
                            var weight = IncludesTax(i, input) && netDivisorRate > 0m
                                ? Math.Max(0m, i.ItemTotal) / (1m + (netDivisorRate / 100m))
                                : Math.Max(0m, i.ItemTotal);
                            return weight * rate;
                        }) / totalWeight;
                    }
                }
            }

            if (shippingHomeRate > 0m && shippingHomeRate != destShippingRate)
            {
                var baseNetShipping = currencyService.Round(input.ShippingAmount / (1m + (shippingHomeRate / 100m)), currencyCode);
                rawShippingTax = destShippingRate > 0m ? baseNetShipping * (destShippingRate / 100m) : 0m;
                shippingTax = roundingMode == OrderRoundingMode.Total
                    ? rawShippingTax
                    : (destShippingRate > 0m ? currencyService.Round(rawShippingTax, currencyCode) : 0m);
                var adjustedGrossShipping = currencyService.Round(baseNetShipping + (destShippingRate > 0m ? currencyService.Round(rawShippingTax, currencyCode) : 0m), currencyCode);
                grossShippingAdjustment += adjustedGrossShipping - input.ShippingAmount;
            }
            else if (destShippingRate > 0m)
            {
                rawShippingTax = input.ShippingAmount - (input.ShippingAmount / (1m + (destShippingRate / 100m)));
                shippingTax = roundingMode == OrderRoundingMode.Total
                    ? rawShippingTax
                    : Math.Max(0m, input.ShippingAmount - currencyService.Round(input.ShippingAmount / (1m + (destShippingRate / 100m)), currencyCode));
            }
        }
        else if (!input.IsTaxExempt && input.IsShippingTaxable && input.ShippingAmount > 0m)
        {
            decimal effectiveShippingRate = 0m;
            if (input.ShippingTaxRate.HasValue)
            {
                effectiveShippingRate = Math.Max(0m, input.ShippingTaxRate.Value);
            }
            else
            {
                // Under gross pricing, weight proportional shipping VAT by NET values across all sellable items
                // (weighting non-taxable items at 0% per EU/UK VAT mixed-goods apportionment).
                var allItemsForShipping = input.TaxableItems;
                var totalWeight = allItemsForShipping.Sum(i =>
                {
                    var netDivisorRate = i.IsTaxable ? Math.Max(0m, i.HomeTaxRate ?? i.TaxRate) : 0m;
                    return IncludesTax(i, input) && netDivisorRate > 0m
                        ? Math.Max(0m, i.ItemTotal) / (1m + (netDivisorRate / 100m))
                        : Math.Max(0m, i.ItemTotal);
                });
                if (totalWeight > 0m)
                {
                    effectiveShippingRate = allItemsForShipping.Sum(i =>
                    {
                        var rate = i.IsTaxable ? Math.Max(0m, i.TaxRate) : 0m;
                        var netDivisorRate = i.IsTaxable ? Math.Max(0m, i.HomeTaxRate ?? i.TaxRate) : 0m;
                        var weight = IncludesTax(i, input) && netDivisorRate > 0m
                            ? Math.Max(0m, i.ItemTotal) / (1m + (netDivisorRate / 100m))
                            : Math.Max(0m, i.ItemTotal);
                        return weight * rate;
                    }) / totalWeight;
                }
            }

            if (effectiveShippingRate > 0m)
            {
                if (input.ShippingPricesIncludeTax)
                {
                    rawShippingTax = input.ShippingAmount - (input.ShippingAmount / (1m + (effectiveShippingRate / 100m)));
                    shippingTax = roundingMode == OrderRoundingMode.Total
                        ? rawShippingTax
                        : Math.Max(0m, input.ShippingAmount - currencyService.Round(input.ShippingAmount / (1m + (effectiveShippingRate / 100m)), currencyCode));
                }
                else
                {
                    rawShippingTax = input.ShippingAmount * (effectiveShippingRate / 100m);
                    shippingTax = roundingMode == OrderRoundingMode.Total
                        ? rawShippingTax
                        : currencyService.Round(rawShippingTax, currencyCode);
                }
            }
        }

        if (roundingMode == OrderRoundingMode.Total)
        {
            var roundedTotal = currencyService.Round(rawLineItemTax + rawShippingTax, currencyCode);
            var roundedShipping = currencyService.Round(rawShippingTax, currencyCode);
            var roundedLines = Math.Max(0m, roundedTotal - roundedShipping);
            if (dynamicVatTotalEffectiveGross > 0m)
            {
                var roundedBaseNet = currencyService.Round(dynamicVatTotalRawBaseNet, currencyCode);
                var roundedDynamicDestTax = currencyService.Round(dynamicVatTotalRawDestTax, currencyCode);
                grossSubtotalAdjustment += (roundedBaseNet + roundedDynamicDestTax) - dynamicVatTotalEffectiveGross;
            }
            return new OrderTaxResult
            {
                TotalTax = roundedTotal,
                LineItemTax = roundedLines,
                ShippingTax = roundedShipping,
                PaymentFeeTax = paymentFeeTax,
                GrossSubtotalAdjustment = currencyService.Round(grossSubtotalAdjustment, currencyCode),
                GrossShippingAdjustment = currencyService.Round(grossShippingAdjustment, currencyCode),
                PricesIncludedTax = input.PricesIncludeTax || isMixed,
                AddedLineItemTax = isMixed ? currencyService.Round(addedLineItemTax, currencyCode) : 0m
            };
        }

        return new OrderTaxResult
        {
            TotalTax = currencyService.Round(lineItemTax + shippingTax, currencyCode),
            LineItemTax = currencyService.Round(lineItemTax, currencyCode),
            ShippingTax = currencyService.Round(shippingTax, currencyCode),
            PaymentFeeTax = paymentFeeTax,
            GrossSubtotalAdjustment = currencyService.Round(grossSubtotalAdjustment, currencyCode),
            GrossShippingAdjustment = currencyService.Round(grossShippingAdjustment, currencyCode),
            PricesIncludedTax = input.PricesIncludeTax || isMixed,
            AddedLineItemTax = isMixed ? currencyService.Round(addedLineItemTax, currencyCode) : 0m
        };

        decimal WithTax(TaxableItemWithDiscounts item, decimal amount) =>
            isMixed && item.IsTaxable && !IncludesTax(item, input)
                ? amount * (1m + (Math.Max(0m, item.TaxRate) / 100m))
                : amount;

        decimal WithoutAddedTax(TaxableItemWithDiscounts item, decimal amount) =>
            isMixed && item.IsTaxable && !IncludesTax(item, input)
                ? amount / (1m + (Math.Max(0m, item.TaxRate) / 100m))
                : amount;
    }

    private static bool IncludesTax(TaxableItemWithDiscounts item, OrderTaxInput input) =>
        item.PricesIncludeTax ?? input.PricesIncludeTax;

    private decimal CalculateUnitGrossBackOutTax(decimal grossLineTotal, int quantity, decimal taxRate, string currencyCode)
    {
        var unitGross = grossLineTotal / quantity;
        var unitNet = currencyService.Round(unitGross / (1m + (taxRate / 100m)), currencyCode);
        var unitTax = Math.Max(0m, unitGross - unitNet);
        return currencyService.Round(unitTax * quantity, currencyCode);
    }

    /// <inheritdoc />
    public LineItemTaxSummary CalculateLineItemTax(LineItemTaxInput request, string currencyCode)
    {
        // Handle tax-exempt case
        if (request.IsTaxExempt)
        {
            return new LineItemTaxSummary
            {
                TotalTax = 0,
                LineItems = request.LineItems.Select(li => new LineItemTaxResult
                {
                    Id = li.Id,
                    Sku = li.Sku,
                    LineTotal = currencyService.Round(li.Amount * li.Quantity, currencyCode),
                    DiscountAmount = 0,
                    ProRatedOrderDiscount = 0,
                    TaxableAmount = 0,
                    TaxRate = 0,
                    TaxAmount = 0
                }).ToList()
            };
        }

        // Pre-compute line totals and line-level discounts so order discounts pro-rate across remaining taxable amounts
        var preparedItems = request.LineItems.Select(item =>
        {
            var lineTotal = currencyService.Round(item.Amount * item.Quantity, currencyCode);
            var itemDiscountAmount = CalculateLineItemDiscount(
                lineTotal,
                item.Quantity,
                item.DiscountType,
                item.DiscountValue,
                currencyCode);
            var remainingAfterLineDiscount = Math.Max(0m, lineTotal - itemDiscountAmount);
            return (Item: item, LineTotal: lineTotal, ItemDiscountAmount: itemDiscountAmount, Remaining: remainingAfterLineDiscount);
        }).ToList();

        var totalRemainingAll = preparedItems.Sum(x => x.Remaining);

        var lineResults = new List<LineItemTaxResult>();
        var totalTax = 0m;

        foreach (var (item, lineTotal, itemDiscountAmount, remaining) in preparedItems)
        {
            // Calculate pro-rated order discount across all remaining items (taxable and non-taxable)
            var proRatedOrderDiscount = 0m;
            if (request.OrderDiscountTotal > 0 && totalRemainingAll > 0 && remaining > 0)
            {
                var proportion = remaining / totalRemainingAll;
                proRatedOrderDiscount = currencyService.Round(
                    request.OrderDiscountTotal * proportion, currencyCode);
            }

            // Calculate taxable amount
            var taxableAmount = Math.Max(0m, remaining - proRatedOrderDiscount);

            // Calculate tax
            var taxAmount = 0m;
            if (item.IsTaxable && item.TaxRate > 0)
            {
                if (item.PricesIncludeTax ?? request.PricesIncludeTax)
                {
                    var rawTax = taxableAmount - (taxableAmount / (1m + (item.TaxRate / 100m)));
                    taxAmount = request.RoundingMode switch
                    {
                        OrderRoundingMode.Unit when item.Quantity > 1 =>
                            CalculateUnitGrossBackOutTax(taxableAmount, item.Quantity, item.TaxRate, currencyCode),
                        OrderRoundingMode.Total => rawTax,
                        _ => Math.Max(0m, taxableAmount - currencyService.Round(taxableAmount / (1m + (item.TaxRate / 100m)), currencyCode))
                    };
                }
                else
                {
                    var rawTax = taxableAmount * (item.TaxRate / 100m);
                    taxAmount = request.RoundingMode switch
                    {
                        OrderRoundingMode.Unit when item.Quantity > 1 =>
                            currencyService.Round(
                                currencyService.Round((taxableAmount / item.Quantity) * (item.TaxRate / 100m), currencyCode) * item.Quantity,
                                currencyCode),
                        OrderRoundingMode.Total => rawTax,
                        _ => currencyService.Round(rawTax, currencyCode)
                    };
                }
            }

            totalTax += taxAmount;

            lineResults.Add(new LineItemTaxResult
            {
                Id = item.Id,
                Sku = item.Sku,
                LineTotal = lineTotal,
                DiscountAmount = itemDiscountAmount,
                ProRatedOrderDiscount = proRatedOrderDiscount,
                TaxableAmount = taxableAmount,
                TaxRate = item.TaxRate,
                TaxAmount = request.RoundingMode == OrderRoundingMode.Total
                    ? currencyService.Round(taxAmount, currencyCode)
                    : taxAmount
            });
        }

        return new LineItemTaxSummary
        {
            TotalTax = currencyService.Round(totalTax, currencyCode),
            LineItems = lineResults
        };
    }

    /// <inheritdoc />
    public decimal CalculateTaxableAmount(
        decimal lineTotal,
        decimal lineItemDiscount,
        decimal orderDiscountTotal,
        decimal totalTaxableAmount,
        string currencyCode)
    {
        var proRatedOrderDiscount = 0m;
        if (orderDiscountTotal > 0 && totalTaxableAmount > 0)
        {
            var proportion = lineTotal / totalTaxableAmount;
            proRatedOrderDiscount = currencyService.Round(orderDiscountTotal * proportion, currencyCode);
        }

        return Math.Max(0, lineTotal - lineItemDiscount - proRatedOrderDiscount);
    }

    /// <inheritdoc />
    public TaxPreviewResult PreviewTax(decimal price, int quantity, decimal taxRate, string currencyCode) =>
        PreviewTax(price, quantity, taxRate, currencyCode, pricesIncludeTax: false, isTaxExempt: false);

    /// <inheritdoc />
    public TaxPreviewResult PreviewTax(
        decimal price,
        int quantity,
        decimal taxRate,
        string currencyCode,
        bool pricesIncludeTax,
        bool isTaxExempt = false)
    {
        var lineTotal = currencyService.Round(price * quantity, currencyCode);

        if (!pricesIncludeTax)
        {
            var taxAmount = isTaxExempt || taxRate <= 0m
                ? 0m
                : currencyService.Round(lineTotal * (taxRate / 100m), currencyCode);
            return new TaxPreviewResult
            {
                Subtotal = lineTotal,
                TaxRate = isTaxExempt ? 0m : taxRate,
                TaxAmount = taxAmount,
                Total = lineTotal + taxAmount
            };
        }

        if (taxRate <= 0m)
        {
            return new TaxPreviewResult
            {
                Subtotal = lineTotal,
                TaxRate = 0m,
                TaxAmount = 0m,
                Total = lineTotal
            };
        }

        var net = currencyService.Round(lineTotal / (1m + (taxRate / 100m)), currencyCode);
        if (isTaxExempt)
        {
            return new TaxPreviewResult
            {
                Subtotal = net,
                TaxRate = 0m,
                TaxAmount = 0m,
                Total = net
            };
        }

        var backedOutTax = Math.Max(0m, lineTotal - net);
        return new TaxPreviewResult
        {
            Subtotal = net,
            TaxRate = taxRate,
            TaxAmount = backedOutTax,
            Total = lineTotal
        };
    }

    /// <inheritdoc />
    public decimal CalculateProportionalShippingTax(
        decimal shippingAmount,
        decimal lineItemTax,
        decimal taxableSubtotal,
        string currencyCode) =>
        CalculateProportionalShippingTax(shippingAmount, lineItemTax, taxableSubtotal, currencyCode, shippingPricesIncludeTax: false);

    /// <inheritdoc />
    public decimal CalculateProportionalShippingTax(
        decimal shippingAmount,
        decimal lineItemTax,
        decimal taxableSubtotal,
        string currencyCode,
        bool shippingPricesIncludeTax)
    {
        if (shippingAmount <= 0 || lineItemTax <= 0 || taxableSubtotal <= 0)
        {
            return 0m;
        }

        var effectiveRate = lineItemTax / taxableSubtotal;
        if (shippingPricesIncludeTax)
        {
            var netShipping = currencyService.Round(shippingAmount / (1m + effectiveRate), currencyCode);
            return Math.Max(0m, shippingAmount - netShipping);
        }

        return currencyService.Round(shippingAmount * effectiveRate, currencyCode);
    }

    /// <summary>
    /// Calculates the discount amount for a line item based on discount type.
    /// </summary>
    private decimal CalculateLineItemDiscount(
        decimal lineTotal,
        int quantity,
        DiscountValueType? discountType,
        decimal? discountValue,
        string currencyCode)
    {
        if (discountType == null || discountValue == null || discountValue.Value <= 0)
        {
            return 0;
        }

        var discountAmount = discountType.Value switch
        {
            DiscountValueType.Percentage =>
                currencyService.Round(lineTotal * (discountValue.Value / 100m), currencyCode),
            DiscountValueType.FixedAmount =>
                currencyService.Round(discountValue.Value * quantity, currencyCode),
            _ => 0m
        };

        // Cap discount at line total
        return Math.Min(discountAmount, lineTotal);
    }

    /// <summary>
    /// Computes the net-weighted proportional home tax rate across ALL sellable items
    /// (including zero-rated and non-taxable items at 0%), matching destination proportional shipping math.
    /// </summary>
    private static decimal CalculateProportionalHomeShippingRate(OrderTaxInput input)
    {
        var allItems = input.TaxableItems;
        var totalWeight = allItems.Sum(i =>
        {
            var rate = i.IsTaxable ? Math.Max(0m, i.HomeTaxRate ?? i.TaxRate) : 0m;
            return IncludesTax(i, input) && rate > 0m
                ? Math.Max(0m, i.ItemTotal) / (1m + (rate / 100m))
                : Math.Max(0m, i.ItemTotal);
        });

        if (totalWeight <= 0m)
        {
            return 0m;
        }

        var weightedSum = allItems.Sum(i =>
        {
            var rate = i.IsTaxable ? Math.Max(0m, i.HomeTaxRate ?? i.TaxRate) : 0m;
            var netWeight = IncludesTax(i, input) && rate > 0m
                ? Math.Max(0m, i.ItemTotal) / (1m + (rate / 100m))
                : Math.Max(0m, i.ItemTotal);
            return netWeight * rate;
        });

        return weightedSum / totalWeight;
    }
}
