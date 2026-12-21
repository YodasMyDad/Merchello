using Merchello.Core.Checkout.Models;
using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.CheckoutNotifications;

/// <summary>
/// Notification published when a checkout is detected as abandoned.
/// Triggered by the abandonment detection background job.
/// </summary>
public class CheckoutAbandonedNotification(
    Guid abandonedCheckoutId,
    Guid? basketId,
    string? customerEmail,
    string? customerName,
    decimal basketTotal,
    string? currencyCode,
    string? recoveryLink,
    string? formattedTotal = null,
    List<AbandonedCheckoutLineItemSnapshot>? lineItems = null,
    string? unsubscribeLink = null,
    int itemCount = 0) : MerchelloNotification
{
    /// <summary>
    /// The ID of the abandoned checkout record.
    /// </summary>
    public Guid AbandonedCheckoutId { get; } = abandonedCheckoutId;

    /// <summary>
    /// The ID of the basket that was abandoned.
    /// </summary>
    public Guid? BasketId { get; } = basketId;

    /// <summary>
    /// The customer's email address.
    /// </summary>
    public string? CustomerEmail { get; } = customerEmail;

    /// <summary>
    /// The customer's name.
    /// </summary>
    public string? CustomerName { get; } = customerName;

    /// <summary>
    /// The total value of the abandoned basket.
    /// </summary>
    public decimal BasketTotal { get; } = basketTotal;

    /// <summary>
    /// The total value of the abandoned basket in the store's currency (optional, populated when available).
    /// </summary>
    public decimal? BasketTotalInStoreCurrency { get; init; }

    /// <summary>
    /// The currency code (e.g., "USD", "GBP").
    /// </summary>
    public string? CurrencyCode { get; } = currencyCode;

    /// <summary>
    /// The recovery link to restore the basket.
    /// </summary>
    public string? RecoveryLink { get; } = recoveryLink;

    /// <summary>
    /// Signed one-click unsubscribe URL for recovery emails.
    /// </summary>
    public string? UnsubscribeLink { get; } = unsubscribeLink;

    /// <summary>
    /// Number of items in the abandoned basket.
    /// </summary>
    public int ItemCount { get; } = itemCount;

    /// <summary>
    /// Snapshot of product/custom line items in the abandoned basket.
    /// </summary>
    public List<AbandonedCheckoutLineItemSnapshot> LineItems { get; } = lineItems ?? [];

    /// <summary>
    /// Formatted total with currency (for email templates).
    /// </summary>
    public string FormattedTotal { get; } = !string.IsNullOrWhiteSpace(formattedTotal)
        ? formattedTotal
        : $"{currencyCode} {basketTotal:N2}";
}
