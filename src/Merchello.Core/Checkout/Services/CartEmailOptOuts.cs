using Merchello.Core.Checkout.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Keeps the "no" of a shopper who unsubscribed from cart emails when the cart itself goes. The row stays with the
/// address, the store and the date, because that row is what stops the next email.
/// </summary>
internal static class CartEmailOptOuts
{
    /// <summary>
    /// Creates a record for an address that has none, for example because the link in an old email was used.
    /// </summary>
    public static AbandonedCheckout Create(string email, Guid? storeId, DateTime nowUtc) => new()
    {
        StoreId = storeId,
        Email = email,
        Status = AbandonedCheckoutStatus.Expired,
        DateCreated = nowUtc,
        LastActivityUtc = nowUtc,
        DateExpired = nowUtc,
        IsUnsubscribed = true,
        DateUnsubscribedUtc = nowUtc
    };

    /// <summary>
    /// The carts whose shopper unsubscribed.
    /// </summary>
    public static IQueryable<AbandonedCheckout> WhereOptedOut(this IQueryable<AbandonedCheckout> checkouts) =>
        checkouts.Where(ac => ac.IsUnsubscribed && ac.Email != null);

    /// <summary>
    /// Leaves out the records that only hold an opt-out. They are not carts.
    /// </summary>
    public static IQueryable<AbandonedCheckout> WithoutOptOutRecords(this IQueryable<AbandonedCheckout> checkouts) =>
        checkouts.Where(ac => !(ac.IsUnsubscribed && ac.BasketId == null && ac.CurrencyCode == null && ac.ItemCount == 0));

    /// <summary>
    /// Removes everything about the cart. The customer stays, so that an erasure also finds an address they used before.
    /// </summary>
    public static Task<int> ReduceToOptOutAsync(this IQueryable<AbandonedCheckout> checkouts, DateTime nowUtc, CancellationToken ct) =>
        checkouts.ExecuteUpdateAsync(
            s => s
                .SetProperty(ac => ac.Status, AbandonedCheckoutStatus.Expired)
                .SetProperty(ac => ac.DateExpired, ac => ac.DateExpired ?? nowUtc)
                .SetProperty(ac => ac.BasketId, (Guid?)null)
                .SetProperty(ac => ac.CustomerName, (string?)null)
                .SetProperty(ac => ac.Culture, (string?)null)
                .SetProperty(ac => ac.AcceptsMarketing, false)
                .SetProperty(ac => ac.RecoveryToken, (string?)null)
                .SetProperty(ac => ac.RecoveryTokenExpiresUtc, (DateTime?)null)
                .SetProperty(ac => ac.RecoveryEmailsSent, 0)
                .SetProperty(ac => ac.LastRecoveryEmailSentUtc, (DateTime?)null)
                .SetProperty(ac => ac.RecoveredInvoiceId, (Guid?)null)
                .SetProperty(ac => ac.BasketTotal, 0m)
                .SetProperty(ac => ac.BasketTotalInStoreCurrency, (decimal?)null)
                .SetProperty(ac => ac.CurrencyCode, (string?)null)
                .SetProperty(ac => ac.CurrencySymbol, (string?)null)
                .SetProperty(ac => ac.ItemCount, 0)
                .SetProperty(ac => ac.ExtendedData, new Dictionary<string, object>()),
            ct);
}
