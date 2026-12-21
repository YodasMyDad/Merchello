namespace Merchello.Core.Reviews.Models;

/// <summary>
/// Visibility state of a locally stored review photo token across all reviews.
/// </summary>
public enum ReviewPhotoAccessState
{
    /// <summary>
    /// Not yet attached to any review (e.g., recently uploaded preview or abandoned upload).
    /// </summary>
    Unreferenced = 0,

    /// <summary>
    /// Attached only to unapproved reviews (Pending, Rejected, or Spam).
    /// </summary>
    Unapproved = 1,

    /// <summary>
    /// Attached to at least one Approved review and safe for public display.
    /// </summary>
    Approved = 2
}
