using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.BackInStock.Models;

/// <summary>
/// Represents a shopper's request to be notified when an out-of-stock product variant returns to stock.
/// </summary>
public class BackInStockSubscription
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    /// <summary>
    /// Store identifier this waitlist subscription belongs to (null for legacy/single-store global rows).
    /// </summary>
    public Guid? StoreId { get; set; }

    /// <summary>
    /// Parent product root ID (stored for efficient admin grouping and cleanup without multiple cascade paths).
    /// </summary>
    public Guid ProductRootId { get; set; }

    /// <summary>
    /// Specific out-of-stock product variant ID the shopper subscribed to.
    /// </summary>
    public Guid ProductId { get; set; }

    /// <summary>
    /// Optional linked customer ID when the shopper was signed in (or matched via GDPR).
    /// </summary>
    public Guid? CustomerId { get; set; }

    /// <summary>
    /// Subscriber email address as entered (scrubbed on GDPR erasure).
    /// </summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>
    /// Lowercased, trimmed email address used for deduplication and GDPR matching (scrubbed on GDPR erasure).
    /// </summary>
    public string NormalizedEmail { get; set; } = string.Empty;

    /// <summary>
    /// Optional storefront culture code captured at sign-up (e.g. "en-GB", "de-DE") for localized emails.
    /// </summary>
    public string? Culture { get; set; }

    /// <summary>
    /// Current lifecycle status of this waitlist subscription.
    /// </summary>
    public BackInStockSubscriptionStatus Status { get; set; } = BackInStockSubscriptionStatus.Active;

    /// <summary>
    /// Random per-subscription nonce embedded inside Data Protection-signed unsubscribe links.
    /// Rotating or scrubbing this invalidates all previously issued unsubscribe links.
    /// </summary>
    public string UnsubscribeNonce { get; set; } = string.Empty;

    /// <summary>
    /// UTC timestamp when the shopper subscribed.
    /// </summary>
    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// UTC timestamp when the restock notification was sent.
    /// </summary>
    public DateTime? NotifiedAtUtc { get; set; }

    /// <summary>
    /// UTC timestamp when the subscriber unsubscribed.
    /// </summary>
    public DateTime? UnsubscribedAtUtc { get; set; }

    /// <summary>
    /// UTC timestamp when the subscription expired.
    /// </summary>
    public DateTime? ExpiredAtUtc { get; set; }

    /// <summary>
    /// Number of restock notification dispatch attempts made for this subscription.
    /// </summary>
    public int NotificationAttempts { get; set; }

    /// <summary>
    /// Optional last error message if restock dispatch failed.
    /// </summary>
    public string? LastError { get; set; }

    public virtual Product Product { get; set; } = null!;

    public virtual ProductRoot ProductRoot { get; set; } = null!;
}
