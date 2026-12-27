namespace Merchello.Core.Settings.Models;

/// <summary>
/// Store-scoped settings for Back-in-Stock Waitlist ("Notify Me") subscriptions and batched restock alerts.
/// </summary>
public class MerchelloStoreBackInStockSettings
{
    /// <summary>
    /// Enables Back-in-Stock Waitlist sign-ups and automated restock emails for this store.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Minimum available stock units required before notifying waitlisted shoppers (default 1).
    /// </summary>
    public int MinimumAvailableStock { get; set; } = 1;

    /// <summary>
    /// Maximum subscribers notified per product per restock batch run (default 100).
    /// </summary>
    public int NotificationBatchSize { get; set; } = 100;

    /// <summary>
    /// Maximum total back-in-stock emails dispatched per store per background run (default 500).
    /// </summary>
    public int MaxNotificationsPerRun { get; set; } = 500;

    /// <summary>
    /// Automatically expire active waitlist subscriptions older than this many days (0 = never expire; default 90).
    /// </summary>
    public int ExpireAfterDays { get; set; } = 90;

    /// <summary>
    /// Hard-delete finished (notified, unsubscribed, or expired) waitlist subscriptions older than this many days (0 = keep forever; default 90).
    /// </summary>
    public int FinishedRetentionDays { get; set; } = 90;
}
