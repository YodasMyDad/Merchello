using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Protocols.Models;

/// <summary>
/// What an agent saw of a checkout, so that it never pays another amount or for something else.
/// </summary>
public record ShownCheckout
{
    /// <summary>The total in the smallest unit of <see cref="Currency"/>.</summary>
    public long Total { get; init; }

    public string Currency { get; init; } = string.Empty;

    /// <summary>A hash of the products, the delivery address and the chosen delivery options.</summary>
    public string Contents { get; init; } = string.Empty;

    /// <summary>The unpaid invoice that <see cref="Total"/> is from. Null when it is from the basket.</summary>
    public Guid? InvoiceId { get; init; }

    internal static ShownCheckout From(
        long total,
        string currency,
        Basket basket,
        IReadOnlyDictionary<Guid, string> deliveryOptions,
        Guid? invoiceId = null) => new()
    {
        Total = total,
        Currency = currency,
        Contents = Hash(basket, deliveryOptions),
        InvoiceId = invoiceId
    };

    /// <summary>
    /// What the agent must be told before it can pay, or null when the checkout is still as it was shown.
    /// </summary>
    internal CheckoutMessageState? FindChange(
        long total,
        string currency,
        Basket basket,
        IReadOnlyDictionary<Guid, string> deliveryOptions)
    {
        if (total != Total || !string.Equals(currency, Currency, StringComparison.OrdinalIgnoreCase))
        {
            return CreateMessage(
                ProtocolMessageCodes.TotalChanged,
                "$.totals",
                $"The total is {total} {currency} instead of {Total} {Currency} (in the smallest unit of the currency). " +
                "Nothing was charged. Complete the checkout again to pay the new total.");
        }

        return HasSameContents(basket, deliveryOptions)
            ? null
            : CreateMessage(
                ProtocolMessageCodes.CheckoutChanged,
                path: null,
                "The products or the delivery of this checkout changed. Nothing was charged. Check them and complete the checkout again.");
    }

    internal bool HasSameContents(Basket basket, IReadOnlyDictionary<Guid, string> deliveryOptions) =>
        string.Equals(Contents, Hash(basket, deliveryOptions), StringComparison.Ordinal);

    private static CheckoutMessageState CreateMessage(string code, string? path, string content) => new()
    {
        Type = ProtocolMessageTypes.Error,
        Code = code,
        Path = path,
        Content = content,
        Severity = ProtocolMessageSeverities.Recoverable
    };

    private static string Hash(Basket basket, IReadOnlyDictionary<Guid, string> deliveryOptions)
    {
        var address = basket.ShippingAddress;
        IEnumerable<string> parts =
        [
            .. basket.LineItems
                .Where(li => li.LineItemType == LineItemType.Product)
                .Select(li => string.Create(CultureInfo.InvariantCulture, $"{li.ProductId}:{li.Sku}:{li.Quantity}"))
                .Order(StringComparer.Ordinal),
            Clean(address.AddressOne),
            Clean(address.TownCity),
            Clean(address.PostalCode),
            Clean(address.CountyState?.RegionCode),
            Clean(address.CountryCode),
            .. deliveryOptions.Select(o => $"{o.Key:N}={o.Value}").Order(StringComparer.Ordinal)
        ];
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));
    }

    private static string Clean(string? value) => value?.Trim().ToUpperInvariant() ?? string.Empty;
}
