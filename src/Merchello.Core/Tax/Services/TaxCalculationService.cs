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
        decimal lineItemTax = 0m;
        decimal rawLineItemTax = 0m;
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
            lineItemTax += roundingMode == OrderRoundingMode.Total
                ? rawFeeTax
                : currencyService.Round(rawFeeTax, currencyCode);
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
                // ShippingTaxRate is null - use weighted average of taxable line item tax rates
                // This is EU/UK VAT compliant for mixed-rate orders
                // Important: Use pre-discount item totals and rates so discounts don't affect shipping tax
                var taxableForShipping = input.TaxableItems.Where(i => i.IsTaxable).ToList();
                var totalTaxableAmount = taxableForShipping.Sum(i => i.ItemTotal);
                if (totalTaxableAmount > 0)
                {
                    // Calculate weighted average tax rate from item rates (not affected by discounts)
                    var weightedTaxRate = taxableForShipping.Sum(i => i.ItemTotal * Math.Max(0m, i.TaxRate)) / totalTaxableAmount;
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
                ShippingTax = roundedShipping
            };
        }

        return new OrderTaxResult
        {
            TotalTax = currencyService.Round(lineItemTax + shippingTax, currencyCode),
            LineItemTax = currencyService.Round(lineItemTax, currencyCode),
            ShippingTax = shippingTax
        };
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
    public TaxPreviewResult PreviewTax(decimal price, int quantity, decimal taxRate, string currencyCode)
    {
        var subtotal = currencyService.Round(price * quantity, currencyCode);
        var taxAmount = currencyService.Round(subtotal * (taxRate / 100m), currencyCode);

        return new TaxPreviewResult
        {
            Subtotal = subtotal,
            TaxRate = taxRate,
            TaxAmount = taxAmount,
            Total = subtotal + taxAmount
        };
    }

    /// <inheritdoc />
    public decimal CalculateProportionalShippingTax(
        decimal shippingAmount,
        decimal lineItemTax,
        decimal taxableSubtotal,
        string currencyCode)
    {
        if (shippingAmount <= 0 || lineItemTax <= 0 || taxableSubtotal <= 0)
        {
            return 0m;
        }

        var effectiveRate = lineItemTax / taxableSubtotal;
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
}
