using Merchello.Core.Customers.Models;
using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.CustomerNotifications;

/// <summary>
/// Notification published after a customer completes account activation using a signed
/// single-use invitation link and links their new Umbraco member account.
/// </summary>
public class CustomerAccountActivatedNotification(
    Customer customer,
    Guid memberKey,
    DateTime activatedAtUtc) : MerchelloNotification
{
    public Customer Customer { get; } = customer;
    public Guid MemberKey { get; } = memberKey;
    public DateTime ActivatedAtUtc { get; } = activatedAtUtc;
}
