using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Locality.Models;

namespace Merchello.Services;

/// <summary>
/// A short hash of everything that decides what a checkout payment is for. It is saved on the invoice when a payment
/// session is created, so checkout can tell exactly whether anything changed before the session is charged.
/// </summary>
internal static class CheckoutPaymentStateFingerprint
{
    /// <summary>
    /// The invoice extended data key the fingerprint is saved under.
    /// </summary>
    internal const string ExtendedDataKey = "CheckoutPaymentState";

    /// <summary>
    /// Builds the fingerprint of one payment session, so a session replaced in another tab never matches. Names, streets
    /// and phone numbers are left out: checkout copies those corrections onto the unpaid invoice instead.
    /// </summary>
    internal static string Create(
        string? paymentSessionId,
        Basket basket,
        CheckoutSession session,
        IEnumerable<CheckoutGiftCardHelper.GiftCardCoverage> giftCardCoverage)
    {
        // The session reference is hashed as is, because gateway references can differ by case alone
        var state = new StringBuilder(paymentSessionId).Append('\n');
        Add(basket.Currency, basket.SubTotal, basket.Discount, basket.Tax, basket.Shipping, basket.PaymentFee ?? 0m, basket.Total);
        foreach (var line in basket.LineItems
                     .Select(li => FormattableString.Invariant($"{li.LineItemType}|{li.ProductId}|{li.Sku}|{li.Quantity}|{li.Amount:0.####}"))
                     .Order(StringComparer.Ordinal))
        {
            Add(line);
        }

        AddAddress(session.ShippingAddress);
        AddAddress(session.BillingAddress);
        foreach (var (groupId, selection) in session.SelectedShippingOptions.OrderBy(o => o.Key))
        {
            // Saving a delivery choice also stores a copy of it under the group's warehouse. Quotes are kept per group.
            if (!session.QuotedShippingCosts.ContainsKey(groupId) &&
                session.QuotedShippingCosts.Values.Any(quote => quote.SelectionKey == selection))
            {
                continue;
            }

            Add(groupId, selection);
        }

        foreach (var (groupId, date) in session.SelectedDeliveryDates.OrderBy(d => d.Key))
        {
            Add(groupId, date.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        }

        Add(session.FulfillmentMode, session.SelectedPickupWarehouseId);
        foreach (var card in giftCardCoverage)
        {
            Add(card.GiftCardId, card.Amount);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(state.ToString())))[..32];

        void AddAddress(Address? address) =>
            Add(address?.Email, address?.CountryCode, address?.CountyState?.RegionCode, address?.PostalCode);

        void Add(params object?[] values)
        {
            foreach (var value in values)
            {
                state.Append(value is decimal number
                    ? number.ToString("0.####", CultureInfo.InvariantCulture)
                    : value?.ToString()?.Trim().ToUpperInvariant());
                state.Append('\n');
            }
        }
    }
}
