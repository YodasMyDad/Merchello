using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// The lines of an invoice as they were before an edit: what each discount was worth, and on which quantities.
/// </summary>
internal sealed class InvoiceDiscountSnapshot
{
    private readonly Dictionary<Guid, decimal> _discountAmounts;

    private InvoiceDiscountSnapshot(Invoice invoice, IReadOnlyCollection<Order> orders)
    {
        PricesIncludeTax = invoice.PricesIncludeTax;
        Lines = orders
            .SelectMany(o => (o.LineItems ?? [])
                .Where(LineItemTaxBasisExtensions.IsPricedLine)
                .Select(li => new EditedDiscountLine(li, li.Quantity, o.WarehouseId, li.AmountInStoreCurrency)))
            .ToList();
        GiftCards = orders.SelectMany(o => o.LineItems ?? []).Where(li => li.LineItemType == LineItemType.GiftCard).ToList();
        Discounts = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType == LineItemType.Discount)
            .ToList();
        _discountAmounts = Discounts.ToDictionary(d => d.Id, d => Math.Abs(d.Amount));
    }

    /// <summary>The invoice's own tax basis before the edit.</summary>
    public bool PricesIncludeTax { get; }

    /// <summary>The sellable lines.</summary>
    public IReadOnlyList<EditedDiscountLine> Lines { get; }

    /// <summary>
    /// The gift cards that were bought. An edit cannot change them. As in checkout, they count for a discount on the whole
    /// order, but not for its minimum.
    /// </summary>
    public IReadOnlyList<LineItem> GiftCards { get; }

    /// <summary>The discount lines.</summary>
    public IReadOnlyList<LineItem> Discounts { get; }

    /// <summary>Takes the snapshot. Call it before anything on the lines is changed.</summary>
    public static InvoiceDiscountSnapshot Take(Invoice invoice, IReadOnlyCollection<Order> orders) => new(invoice, orders);

    /// <summary>What a discount was worth before the edit, as a positive amount.</summary>
    public decimal GetAmount(Guid discountLineId) => _discountAmounts.GetValueOrDefault(discountLineId);
}
