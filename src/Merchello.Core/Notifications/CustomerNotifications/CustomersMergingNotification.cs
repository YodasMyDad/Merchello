using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.CustomerNotifications;

/// <summary>
/// Cancelable notification published before two customers are merged.
/// Handlers may inspect the merge plan or cancel the merge.
/// </summary>
public class CustomersMergingNotification(
    Customer sourceCustomer,
    Customer targetCustomer,
    MergeCustomersParameters parameters)
    : MerchelloCancelableNotification<Customer>(targetCustomer)
{
    /// <summary>
    /// The customer record that will be absorbed and deleted.
    /// </summary>
    public Customer SourceCustomer { get; } = sourceCustomer;

    /// <summary>
    /// The surviving canonical customer record.
    /// </summary>
    public Customer TargetCustomer => Entity;

    /// <summary>
    /// The merge options and conflict resolution strategies.
    /// </summary>
    public MergeCustomersParameters Parameters { get; } = parameters;
}
