using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Reviews.Models;

/// <summary>
/// Scheduled or dispatched post-purchase review invitation for an order/invoice.
/// Raw tokens are never stored; only SHA-256 <see cref="TokenHash"/> is persisted.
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

    public DateTime TokenExpiresUtc { get; set; }

    public string ProviderAlias { get; set; } = Constants.ReviewProviders.Aliases.Merchello;

    public ReviewInvitationStatus Status { get; set; } = ReviewInvitationStatus.Scheduled;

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
