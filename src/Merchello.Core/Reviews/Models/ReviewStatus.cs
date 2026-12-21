namespace Merchello.Core.Reviews.Models;

/// <summary>
/// Moderation status of a customer product review.
/// </summary>
public enum ReviewStatus
{
    Pending = 0,
    Approved = 1,
    Rejected = 2,
    Spam = 3
}
