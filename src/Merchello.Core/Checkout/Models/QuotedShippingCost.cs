using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Locality.Models;

namespace Merchello.Core.Checkout.Models;

/// <summary>
/// Represents a quoted shipping cost preserved through checkout completion.
/// Stored in the checkout session to ensure the rate shown to the customer
/// is the rate charged on the invoice, scoped to the specific selection, destination, and basket contents.
/// </summary>
public record QuotedShippingCost(
    decimal Cost,
    DateTime QuotedAt,
    string? SelectionKey = null,
    string? BasketFingerprint = null,
    bool RatesIncludeTax = false)
{
    public static readonly TimeSpan DefaultQuoteLifetime = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The delivery date the shopper chose together with this option.
    /// </summary>
    public DateTime? DeliveryDate { get; init; }

    /// <summary>
    /// What the provider charges for <see cref="DeliveryDate"/>, in the store currency. Not part of <see cref="Cost"/>.
    /// </summary>
    public decimal? DeliveryDateSurcharge { get; init; }

    public bool IsValidFor(string? selectionKey, string? basketFingerprint, DateTime? utcNow = null)
    {
        var now = utcNow ?? DateTime.UtcNow;
        if (now - QuotedAt > DefaultQuoteLifetime)
        {
            return false;
        }

        if (string.IsNullOrEmpty(SelectionKey) ||
            !string.Equals(SelectionKey, selectionKey, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(BasketFingerprint) &&
            !string.Equals(BasketFingerprint, basketFingerprint, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// The price the shopper was shown counts for as long as it was promised, so a new quote for the same delivery, address and
    /// items can only be lower. The price that is kept also keeps its time, or asking again would extend it without end.
    /// </summary>
    public QuotedShippingCost KeepLowerPriceOf(QuotedShippingCost? earlier) =>
        earlier != null && earlier.Cost < Cost && earlier.IsValidFor(SelectionKey, BasketFingerprint)
            ? this with { Cost = Math.Max(0m, earlier.Cost), QuotedAt = earlier.QuotedAt }
            : this;

    public static string ComputeBasketFingerprint(Basket basket, Address? shippingAddress = null)
    {
        var address = shippingAddress ?? basket.ShippingAddress;
        var country = address?.CountryCode?.Trim().ToUpperInvariant() ?? string.Empty;
        var region = address?.CountyState?.RegionCode?.Trim().ToUpperInvariant() ?? string.Empty;
        var postal = address?.PostalCode?.Trim().ToUpperInvariant() ?? string.Empty;

        var items = basket.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .OrderBy(li => (int)li.LineItemType)
            .ThenBy(li => li.ProductId)
            .ThenBy(li => li.Sku ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(li => li.Quantity)
            .ThenBy(li => li.Amount)
            .Select(li => string.Create(
                CultureInfo.InvariantCulture,
                $"{(int)li.LineItemType}:{li.ProductId:N}:{li.Sku}:{li.Quantity}:{li.Amount:F4}"));

        var raw = $"{country}|{region}|{postal}|{string.Join(";", items)}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash);
    }
}
