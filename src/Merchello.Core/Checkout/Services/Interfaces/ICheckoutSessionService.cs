using Merchello.Core.Checkout.Models;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Upsells.Models;

namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// Service for managing checkout session state.
/// </summary>
public interface ICheckoutSessionService
{
    /// <summary>
    /// Gets the current checkout session for a basket, creating one if it doesn't exist.
    /// </summary>
    Task<CheckoutSession> GetSessionAsync(Guid basketId, CancellationToken ct = default);

    /// <summary>
    /// Saves billing and shipping addresses to the session.
    /// </summary>
    Task SaveAddressesAsync(SaveSessionAddressesParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Sets the current checkout step.
    /// </summary>
    Task SetCurrentStepAsync(Guid basketId, CheckoutStep step, CancellationToken ct = default);

    /// <summary>
    /// Saves shipping selections to the session.
    /// </summary>
    Task SaveShippingSelectionsAsync(SaveSessionShippingSelectionsParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Clears the checkout session for a basket.
    /// </summary>
    Task ClearSessionAsync(Guid basketId, CancellationToken ct = default);

    /// <summary>
    /// Saves just the email to the session's billing address.
    /// Used for abandoned checkout capture and payment initialization.
    /// Does NOT clear shipping selections (unlike SaveAddressesAsync).
    /// </summary>
    Task SaveEmailAsync(Guid basketId, string email, CancellationToken ct = default);

    /// <summary>
    /// Stores upsell impressions in the checkout session for conversion attribution.
    /// </summary>
    Task AddUpsellImpressionsAsync(AddUpsellImpressionsParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Caches a basket in the per-request cache (HttpContext.Items).
    /// </summary>
    /// <param name="basket">The basket to cache.</param>
    void CacheBasket(Basket basket);

    /// <summary>
    /// Gets a basket from the per-request cache.
    /// </summary>
    /// <returns>The basket, or null if not found in the cache.</returns>
    Basket? GetCachedBasket();

    /// <summary>
    /// Sets the invoice ID created from this checkout session.
    /// Used for security validation during payment.
    /// </summary>
    /// <param name="basketId">The basket ID.</param>
    /// <param name="invoiceId">The invoice ID created from this checkout.</param>
    /// <param name="ct">Cancellation token.</param>
    Task SetInvoiceIdAsync(Guid basketId, Guid invoiceId, CancellationToken ct = default);

    /// <summary>
    /// Clears any unpaid checkout invoice ID bound to the checkout session (for example after
    /// a tax/shipping jurisdiction or billing email change invalidates the previous invoice).
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    Task ClearInvoiceIdAsync(Guid basketId, CancellationToken ct = default) =>
        SetInvoiceIdAsync(basketId, Guid.Empty, ct);

    /// <summary>
    /// Records that a customer removed an auto-added upsell product, preventing re-addition.
    /// </summary>
    Task TrackRemovedAutoAddAsync(Guid basketId, RemovedAutoAddRecord record, CancellationToken ct = default);

    /// <summary>
    /// Saves the selected payment method in the checkout session for payment method fee calculation.
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    Task SaveSelectedPaymentMethodAsync(
        Guid basketId,
        string? providerAlias,
        string? methodAlias,
        CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Persists the list of applied gift cards in the checkout session.
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    Task SaveAppliedGiftCardsAsync(
        Guid basketId,
        List<AppliedGiftCardSessionItem> appliedGiftCards,
        CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Remembers the total of a quote that this browser was shown, see <see cref="CheckoutSession.QuoteTotalShown"/>.
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    Task SaveQuoteTotalShownAsync(Guid basketId, decimal total, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Remembers the total of a quote that an express wallet was given and the destination it is for, see
    /// <see cref="CheckoutSession.QuoteTotalInWallet"/>.
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    Task SaveQuoteTotalInWalletAsync(Guid basketId, decimal total, string destination, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Remembers that this browser loaded a page of its quote, see <see cref="CheckoutSession.IsQuotePageShown"/>.
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    Task SaveQuotePageShownAsync(Guid basketId, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Remembers that a payment of a quote was refused and named this total. It counts as shown for the payments that
    /// arrive a moment after that, see <see cref="CheckoutSession.QuoteTotalReadFromUtc"/>.
    /// </summary>
    /// <param name="basketId">The basket of the session.</param>
    /// <param name="total">The total that the refusal names.</param>
    /// <param name="walletDestination">The destination in the express wallet, or null for a payment of the page.</param>
    /// <param name="ct">Cancellation token.</param>
    async Task SaveQuoteTotalRefusedAsync(Guid basketId, decimal total, string? walletDestination, CancellationToken ct = default)
    {
        if (walletDestination != null)
        {
            await SaveQuoteTotalInWalletAsync(basketId, total, walletDestination, ct);
            return;
        }

        await SaveQuoteTotalShownAsync(basketId, total, ct);
        await SaveQuotePageShownAsync(basketId, ct);
    }

    /// <summary>
    /// When the payment request that is running now arrived, before its body was read, or null when that is not known.
    /// </summary>
    DateTime? PaymentArrivedAtUtc => null;

    /// <summary>
    /// Persists or clears the active express checkout provider order ID bound to this checkout session.
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    Task SaveActiveExpressOrderAsync(
        Guid basketId,
        string? orderId,
        string? providerAlias,
        CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Persists customer order note, delivery instructions, and gift options in the checkout session.
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    Task SaveOrderNotesAsync(
        Guid basketId,
        string? customerNote,
        string? deliveryInstructions,
        bool isGift,
        string? giftMessage,
        CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Persists the checkout fulfillment mode ("ship" or "pickup") and optional pickup warehouse ID.
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    Task SaveFulfillmentModeAsync(
        Guid basketId,
        string fulfillmentMode,
        Guid? pickupWarehouseId,
        Address? effectiveShippingAddress = null,
        CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Takes out what a shopper typed: addresses, notes, the marketing choice and gift cards. The rest of the checkout stays.
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    Task RemoveShopperDetailsAsync(RemoveShopperDetailsParameters parameters, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Remembers which email address the details in the checkout came with.
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    Task SaveDetailsEmailAsync(SaveDetailsEmailParameters parameters, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Takes what a shopper typed to the session of another basket, and ends the session of the basket that is gone.
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    Task MoveSessionAsync(MoveCheckoutSessionParameters parameters, CancellationToken ct = default) => Task.CompletedTask;
}
