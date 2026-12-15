using Merchello.Core.Notifications.Base;
using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Notifications.Reviews;

/// <summary>
/// Notification raised when a post-purchase review invitation or reminder email should be dispatched.
/// </summary>
public class ReviewInvitationEmailNotification(
    ReviewInvitation invitation,
    string submitUrl,
    string unsubscribeUrl,
    string invoiceNumber,
    IReadOnlyList<ReviewInvitationProductItem> items,
    bool isReminder = false) : MerchelloNotification
{
    public ReviewInvitation Invitation { get; } = invitation;

    public Guid? StoreId => Invitation.StoreId;

    public string CustomerEmail => Invitation.CustomerEmail;

    public string CustomerName => Invitation.CustomerName;

    public string InvoiceNumber { get; } = invoiceNumber;

    public string SubmitUrl { get; } = submitUrl;

    public string UnsubscribeUrl { get; } = unsubscribeUrl;

    public IReadOnlyList<ReviewInvitationProductItem> Items { get; } = items;

    public bool IsReminder { get; } = isReminder;
}
