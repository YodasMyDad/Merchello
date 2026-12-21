using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Reviews.Providers.Models;

/// <summary>
/// Request payload passed to an <see cref="Interfaces.IReviewProvider"/> to send a post-purchase review invitation.
/// </summary>
public class ReviewInvitationDispatchRequest
{
    public required ReviewInvitation Invitation { get; init; }

    public string InvoiceNumber { get; init; } = string.Empty;

    public DateTime OrderDateUtc { get; init; } = DateTime.UtcNow;

    public string StoreName { get; init; } = string.Empty;

    public string? StoreWebsiteUrl { get; init; }

    public string? SubmitUrl { get; init; }

    public string? UnsubscribeUrl { get; init; }

    public bool IsReminder { get; init; }

    public int FeedbackDelayDays { get; init; }

    public IReadOnlyList<ReviewInvitationProductItem> Items { get; init; } = [];
}
