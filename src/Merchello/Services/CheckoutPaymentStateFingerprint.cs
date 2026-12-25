using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Extensions;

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
    /// Builds the fingerprint of one payment session, so a session replaced in another tab never matches.
    /// </summary>
    /// <param name="paymentSessionId">The gateway's reference. It is hashed as is, because references can differ by case alone.</param>
    /// <param name="order">What <see cref="DescribeOrder"/> returned.</param>
    /// <param name="giftCardCoverage">What each gift card pays.</param>
    internal static string Create(
        string? paymentSessionId,
        string order,
        IEnumerable<CheckoutGiftCardHelper.GiftCardCoverage> giftCardCoverage)
    {
        var cards = giftCardCoverage
            .Select(card => FormattableString.Invariant($"{card.GiftCardId}|{card.Amount:0.####}"))
            .Order(StringComparer.Ordinal);
        var state = string.Join('\n', [paymentSessionId, order, .. cards]);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(state)))[..32];
    }

    /// <summary>
    /// Describes what the shopper pays for, as the page shows it. Call this before the invoice is made: that works on the
    /// basket in memory, for example to refresh its discounts, and those changes are not saved.
    /// </summary>
    /// <remarks>
    /// Nothing in it may be random or made again while the order stays the same, or the check before the charge never
    /// passes. Names, streets and phone numbers are left out: checkout copies those corrections onto the unpaid invoice.
    /// </remarks>
    internal static string DescribeOrder(Basket basket, CheckoutSession session)
    {
        var state = new StringBuilder();
        Add(basket.Currency, basket.SubTotal, basket.Discount, basket.Tax, basket.Shipping, basket.PaymentFee ?? 0m, basket.Total);
        foreach (var line in basket.LineItems
                     .Select(li => FormattableString.Invariant(
                         $"{li.LineItemType}|{li.ProductId}|{GetCode(li)}|{li.Quantity}|{li.Amount:0.####}|{li.PresentmentUnitPriceOverride:0.####}"))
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
        return state.ToString();

        // A discount line gets a new SKU each time the basket is calculated. The discount, and the item it is for, stay the same.
        static string? GetCode(LineItem line) => line.LineItemType == LineItemType.Discount
            ? $"{line.ExtendedData.GetValueOrDefault(Constants.ExtendedDataKeys.DiscountId)?.UnwrapJsonElement()}|{line.DependantLineItemSku}"
            : line.Sku;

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
