using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Locality.Models;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// A basket that the shopper collects. The session of their browser knows it. The basket itself keeps the pickup location,
/// and has the address of that location for its delivery address. A browser that opens the basket later, or whose session
/// has ended, learns it from the basket. Otherwise it would have the order sent to the shop.
/// </summary>
internal static class BasketPickup
{
    private const string Mode = "pickup";

    public static bool IsChosenIn(CheckoutSession session) =>
        string.Equals(session.FulfillmentMode, Mode, StringComparison.OrdinalIgnoreCase);

    public static Guid? GetLocation(Basket basket) =>
        basket.GetProtectedExtendedData().TryGetValue(Constants.ExtendedDataKeys.PickupOriginWarehouseId, out var value) &&
        Guid.TryParse(value, out var warehouseId) &&
        warehouseId != Guid.Empty
            ? warehouseId
            : null;

    /// <param name="basket">The basket to change.</param>
    /// <param name="warehouseId">Where it is collected, or null when it is delivered.</param>
    /// <returns>Whether that is a change.</returns>
    public static bool SetLocation(Basket basket, Guid? warehouseId)
    {
        if (GetLocation(basket) == warehouseId)
        {
            return false;
        }

        var data = basket.GetProtectedExtendedData();
        data.Remove(Constants.ExtendedDataKeys.PickupOriginWarehouseId);
        if (warehouseId is { } id)
        {
            data[Constants.ExtendedDataKeys.PickupOriginWarehouseId] = id.ToString("D");
        }

        basket.SetProtectedExtendedData(data);
        return true;
    }

    /// <summary>
    /// The session of this browser, which collects the basket when the shopper chose that elsewhere. A browser with a
    /// delivery address of its own goes on delivering, see <see cref="UseChoiceOf"/>.
    /// </summary>
    public static async Task<CheckoutSession> GetSessionAsync(ICheckoutSessionService sessions, Basket basket, CancellationToken ct)
    {
        var session = await sessions.GetSessionAsync(basket.Id, ct);
        return session == null || BillingAddressBox.HasAddress(session.ShippingAddress)
            ? session!
            : await OpenAsync(sessions, basket, session, ct);
    }

    /// <summary>
    /// The session of a browser that starts with this basket as it is.
    /// </summary>
    public static async Task<CheckoutSession> OpenAsync(
        ICheckoutSessionService sessions,
        Basket basket,
        CheckoutSession session,
        CancellationToken ct)
    {
        if (IsChosenIn(session) || GetLocation(basket) is not { } warehouseId)
        {
            return session;
        }

        await sessions.SaveFulfillmentModeAsync(basket.Id, Mode, warehouseId, basket.ShippingAddress, ct);
        return await sessions.GetSessionAsync(basket.Id, ct);
    }

    /// <summary>
    /// Two browsers can have the same basket, and collect it in one and have it delivered in the other. The basket follows
    /// the browser that goes on with the checkout.
    /// </summary>
    /// <returns>Whether the basket was as another browser left it.</returns>
    public static bool UseChoiceOf(CheckoutSession session, Basket basket)
    {
        var warehouseId = IsChosenIn(session) ? session.SelectedPickupWarehouseId : null;
        if (QuotedBasket.IsQuote(basket) || !SetLocation(basket, warehouseId))
        {
            return false;
        }

        basket.ShippingAddress = BillingAddressBox.Copy(session.ShippingAddress);
        return true;
    }

    /// <summary>
    /// Where the order goes when the shopper chooses delivery: to the address they had before they chose to collect it. One
    /// who only filled in the billing form since then, with the box ticked, gave one address for both.
    /// </summary>
    /// <returns>The address, which can be no more than a country, and whether the box is ticked.</returns>
    public static (Address Delivery, bool IsSameAsBilling) GetDelivery(CheckoutSession session, Basket basket)
    {
        var wasPickup = IsChosenIn(session);
        var billing = QuoteBuyer.HasContent(session.BillingAddress) ? session.BillingAddress : basket.BillingAddress;
        var delivery = wasPickup
            ? session.StashedShippingAddress
            : QuoteBuyer.HasContent(session.ShippingAddress) ? session.ShippingAddress : basket.ShippingAddress;
        var isTicked = wasPickup ? session.StashedShippingSameAsBilling ?? true : session.ShippingSameAsBilling;
        if ((isTicked && !BillingAddressBox.HasAddress(delivery) && BillingAddressBox.HasAddress(billing)) || !QuoteBuyer.HasContent(delivery))
        {
            delivery = billing;
        }

        return (BillingAddressBox.Copy(delivery), isTicked && !BillingAddressBox.IsAnotherAddress(billing, delivery));
    }
}
