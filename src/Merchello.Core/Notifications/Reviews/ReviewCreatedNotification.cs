using Merchello.Core.Notifications.Base;
using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Notifications.Reviews;

/// <summary>
/// Published after a new product review is created.
/// </summary>
public class ReviewCreatedNotification(ProductReview review) : MerchelloNotification
{
    public ProductReview Review { get; } = review;
}
