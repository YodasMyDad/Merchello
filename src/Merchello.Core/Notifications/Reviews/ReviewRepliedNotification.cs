using Merchello.Core.Notifications.Base;
using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Notifications.Reviews;

/// <summary>
/// Published when a merchant saves or updates a public reply on a review.
/// </summary>
public class ReviewRepliedNotification(ProductReview review) : MerchelloNotification
{
    public ProductReview Review { get; } = review;
}
