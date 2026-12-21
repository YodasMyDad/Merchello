namespace Merchello.Core.Reviews.Models;

/// <summary>
/// Order lifecycle event that schedules a post-purchase review invitation.
/// </summary>
public enum ReviewInvitationTrigger
{
    ShipmentCreated = 0,
    OrderDelivered = 1,
    OrderPaid = 2
}
