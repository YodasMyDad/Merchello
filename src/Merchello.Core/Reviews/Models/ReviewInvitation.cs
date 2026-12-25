using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Reviews.Models;

/// <summary>
/// Scheduled or dispatched post-purchase review invitation for an order/invoice.
/// Raw tokens are never stored; only their SHA-256 hashes are persisted.
/// </summary>
public class ReviewInvitation
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid? StoreId { get; set; }

    public Guid InvoiceId { get; set; }

    public Invoice? Invoice { get; set; }

    public Guid? OrderId { get; set; }

    public Guid? CustomerId { get; set; }

    public string CustomerEmail { get; set; } = string.Empty;

    public string CustomerName { get; set; } = string.Empty;

    public string TokenHash { get; set; } = string.Empty;

    /// <summary>
    /// Hash of the link in the reminder. The link of the first e-mail (<see cref="TokenHash"/>) works next to it.
    /// </summary>
    public string? ReminderTokenHash { get; set; }

    public DateTime TokenExpiresUtc { get; set; }

    public string ProviderAlias { get; set; } = Constants.ReviewProviders.Aliases.Merchello;

    public ReviewInvitationStatus Status { get; set; } = ReviewInvitationStatus.Scheduled;

    /// <summary>
    /// When the next e-mail may go out. Moved on while an e-mail is being sent, and between tries of a reminder.
    /// </summary>
    public DateTime ScheduledForUtc { get; set; }

    public DateTime? SentAtUtc { get; set; }

    public DateTime? CompletedAtUtc { get; set; }

    public DateTime? ReminderSentAtUtc { get; set; }

    public int AttemptCount { get; set; }

    public string? LastError { get; set; }

    public string? ProductItemsJson { get; set; }

    public string? ExternalReferenceId { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;
}
