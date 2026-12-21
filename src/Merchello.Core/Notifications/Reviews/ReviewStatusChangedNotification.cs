using Merchello.Core.Notifications.Base;
using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Notifications.Reviews;

/// <summary>
/// Published when a product review's moderation status changes (e.g., Approved -> Rejected/Pending/Spam).
/// </summary>
public class ReviewStatusChangedNotification(
    ProductReview review,
    ReviewStatus oldStatus,
    ReviewStatus newStatus) : MerchelloNotification
{
    public ProductReview Review { get; } = review;

    public ReviewStatus OldStatus { get; } = oldStatus;

    public ReviewStatus NewStatus { get; } = newStatus;
}
