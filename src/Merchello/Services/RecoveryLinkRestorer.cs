using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Locking;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Services;

/// <summary>
/// Restores the basket of a recovery link after the shopper asked for it, for the page of the link and for the API.
/// </summary>
internal static class RecoveryLinkRestorer
{
    private const int MaxAttempts = 4;

    /// <summary>
    /// Several presses of the button at once wait for each other. Without this, each one changes the basket under the
    /// others, and one of them can lose every attempt. It is only taken here and before any other lock, so nobody who
    /// holds one waits for it, and it does not wait for a payment of the basket.
    /// </summary>
    private static readonly RequestLock Locks = new(64, holdsBackNotifications: false);

    /// <param name="token">The token of the link, already checked.</param>
    /// <param name="validatedBasket">The basket the link stands for.</param>
    /// <param name="isUnownedCustomerBasket">
    /// The basket belongs to a customer who is not signed in here. The visitor gets a copy of the items, without the
    /// customer's addresses and tax exemption.
    /// </param>
    /// <param name="countsCopyAsRecovered">Whether the checkout counts as recovered when the visitor gets such a copy.</param>
    /// <param name="abandonedCheckoutService">Marks the checkout as recovered.</param>
    /// <param name="checkoutService">Opens and reprices the basket.</param>
    /// <param name="checkoutSessionService">Gets the restored addresses.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task<RestoredRecoveryBasket> RestoreAsync(
        string token,
        Basket validatedBasket,
        bool isUnownedCustomerBasket,
        bool countsCopyAsRecovered,
        IAbandonedCheckoutService abandonedCheckoutService,
        ICheckoutService checkoutService,
        ICheckoutSessionService checkoutSessionService,
        CancellationToken ct) =>
        Locks.ExecuteAsync(
            validatedBasket.Id,
            () => RestoreWithRetriesAsync(
                token, validatedBasket, isUnownedCustomerBasket, countsCopyAsRecovered, abandonedCheckoutService, checkoutService, checkoutSessionService, ct),
            ct);

    private static async Task<RestoredRecoveryBasket> RestoreWithRetriesAsync(
        string token,
        Basket validatedBasket,
        bool isUnownedCustomerBasket,
        bool countsCopyAsRecovered,
        IAbandonedCheckoutService abandonedCheckoutService,
        ICheckoutService checkoutService,
        ICheckoutSessionService checkoutSessionService,
        CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await TryRestoreAsync(
                    token, validatedBasket, isUnownedCustomerBasket, countsCopyAsRecovered, abandonedCheckoutService, checkoutService, checkoutSessionService, ct);
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxAttempts)
            {
                // Another request, or a press that another server handles, changed the basket. Every step can run again: the
                // second time it finds the work done.
            }
        }
    }

    private static async Task<RestoredRecoveryBasket> TryRestoreAsync(
        string token,
        Basket validatedBasket,
        bool isUnownedCustomerBasket,
        bool countsCopyAsRecovered,
        IAbandonedCheckoutService abandonedCheckoutService,
        ICheckoutService checkoutService,
        ICheckoutSessionService checkoutSessionService,
        CancellationToken ct)
    {
        var recovered = validatedBasket;
        if (!isUnownedCustomerBasket)
        {
            var restored = await abandonedCheckoutService.RestoreBasketFromRecoveryAsync(token, ct);
            if (restored.ResultObject == null)
            {
                return new RestoredRecoveryBasket
                {
                    ErrorMessage = restored.Messages.FirstOrDefault()?.Message ?? "Unable to recover basket."
                };
            }

            recovered = restored.ResultObject;
        }

        var opened = await checkoutService.OpenRecoveredBasketAsync(
            new OpenRecoveredBasketParameters { Basket = recovered, IsOwnBasket = !isUnownedCustomerBasket }, ct);
        var basket = opened.Basket;

        if (isUnownedCustomerBasket &&
            countsCopyAsRecovered &&
            await abandonedCheckoutService.GetByRecoveryTokenAsync(token, ct) is { } abandonedCheckout)
        {
            await abandonedCheckoutService.MarkAsRecoveredAsync(abandonedCheckout.Id, ct);
        }

        // Refresh catalog prices, totals, and promotional discounts
        var warnings = await checkoutService.RefreshRecoveredBasketAsync(basket, ct);

        // Sync restored addresses to the checkout session so the checkout shows them immediately
        if (!opened.IsVisitorsBasket)
        {
            var billing = basket.BillingAddress ?? new Address();
            var shipping = basket.ShippingAddress ?? new Address();
            await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
            {
                BasketId = basket.Id,
                Billing = billing,
                Shipping = shipping,
                SameAsBilling = string.IsNullOrWhiteSpace(shipping.AddressOne) ||
                                string.Equals(billing.AddressOne, shipping.AddressOne, StringComparison.OrdinalIgnoreCase),
                PreserveExistingMarketingPreference = true,
                HasExplicitMarketingPreference = false
            }, ct);
        }

        return new RestoredRecoveryBasket { Basket = basket, Warnings = warnings, HasSetAsideBasket = opened.HasSetAsideBasket };
    }
}
