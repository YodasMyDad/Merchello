namespace Merchello.Core.Reviews.Models;

/// <summary>
/// Lifecycle status of a post-purchase review invitation.
/// </summary>
public enum ReviewInvitationStatus
{
    Scheduled = 0,
    Sent = 1,
    Completed = 2,
    Cancelled = 3,
    Failed = 4,
    OptedOut = 5
}
