using Merchello.Core.Notifications.Base;
using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Notifications.Reviews;

/// <summary>
/// Published when a product review transitions to Approved.
/// </summary>
public class ReviewApprovedNotification(ProductReview review) : MerchelloNotification
{
    public ProductReview Review { get; } = review;
}
