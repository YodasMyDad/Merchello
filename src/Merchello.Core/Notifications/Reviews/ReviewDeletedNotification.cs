using Merchello.Core.Notifications.Base;
using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Notifications.Reviews;

/// <summary>
/// Published after a product review has been deleted.
/// </summary>
public class ReviewDeletedNotification(
    Guid reviewId,
    Guid productRootId,
    ReviewStatus previousStatus,
    Guid? storeId = null) : MerchelloNotification
{
    public Guid ReviewId { get; } = reviewId;

    public Guid ProductRootId { get; } = productRootId;

    public ReviewStatus PreviousStatus { get; } = previousStatus;

    public Guid? StoreId { get; } = storeId;
}
