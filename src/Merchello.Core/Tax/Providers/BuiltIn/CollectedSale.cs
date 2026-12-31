using Merchello.Core.Tax.Providers.Models;

namespace Merchello.Core.Tax.Providers.BuiltIn;

/// <summary>
/// The amounts of a sale whose tax was charged without asking the tax provider, divided over its lines and the delivery so
/// that they add up to what the customer paid.
/// </summary>
internal sealed record CollectedSale(List<CollectedSaleLine> Lines, decimal Shipping, decimal ShippingTax)
{
    public static CollectedSale From(TaxTransactionCommitRequest request)
    {
        var lines = request.LineItems
            .Where(li => li.Quantity > 0)
            .Select(li => new CollectedSaleLine(
                li.LineItemId,
                li.Sku,
                li.Name,
                li.Quantity,
                (li.UnitPrice * li.Quantity) - li.Discount,
                li.TaxAmount,
                li.TaxGroupId,
                li.TaxCode,
                // Without a tax rate of our own a line counts as not taxable, although its product is
                li.IsTaxable || (!request.IsTaxExempt && li.TaxGroupId is { } group && group != Guid.Empty)))
            .ToList();
        if (lines.Count == 0 && request.SubTotal > 0m)
        {
            // A renewal without an order has no lines
            lines.Add(new CollectedSaleLine(null, "SALE", "Sale", 1, request.SubTotal, 0m, null, null, !request.IsTaxExempt));
        }

        var restOfTax = request.TotalTax - lines.Sum(li => li.Tax);
        if (request.ShippingAmount <= 0m && lines.Count > 0)
        {
            lines[^1] = lines[^1] with { Tax = lines[^1].Tax + restOfTax };
            restOfTax = 0m;
        }

        return new CollectedSale(lines, Math.Max(0m, request.ShippingAmount), restOfTax);
    }

    /// <summary>
    /// A request to calculate the tax of this sale.
    /// </summary>
    /// <param name="request">The sale.</param>
    /// <param name="includesTax">Whether to send the amounts with the tax that was paid.</param>
    public TaxCalculationRequest ToCalculationRequest(TaxTransactionCommitRequest request, bool includesTax) =>
        new()
        {
            ShippingAddress = request.TaxAddress ?? request.ShippingAddress,
            BillingAddress = request.BillingAddress,
            OriginAddress = request.OriginAddress,
            CurrencyCode = request.CurrencyCode,
            LineItems = Lines.Select(li => new TaxableLineItem
            {
                LineItemId = li.LineItemId,
                Sku = li.Sku,
                Name = li.Name,
                Amount = (li.NetAmount + (includesTax ? li.Tax : 0m)) / li.Quantity,
                Quantity = li.Quantity,
                TaxGroupId = li.TaxGroupId,
                TaxCode = li.TaxCode,
                IsTaxable = li.IsTaxable
            }).ToList(),
            ShippingAmount = Shipping + (includesTax ? ShippingTax : 0m),
            CustomerId = request.CustomerId,
            CustomerEmail = request.CustomerEmail,
            IsTaxExempt = request.IsTaxExempt,
            TaxExemptionNumber = request.TaxExemptionNumber,
            TransactionDate = request.TransactionDateUtc,
            ReferenceNumber = request.InvoiceNumber,
            IsEstimate = false,
            PricesIncludeTax = includesTax,
            ShippingPricesIncludeTax = includesTax,
            ExtendedData = request.ExtendedData
        };
}
