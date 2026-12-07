using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.CustomerNotifications;

/// <summary>
/// Notification published after a source customer has been merged into a surviving target customer.
/// </summary>
public class CustomersMergedNotification(
    Customer targetCustomer,
    Guid sourceCustomerId,
    CustomerMergeResultDto result) : MerchelloNotification
{
    public Customer TargetCustomer { get; } = targetCustomer;

    public Guid SourceCustomerId { get; } = sourceCustomerId;

    public CustomerMergeResultDto Result { get; } = result;
}
