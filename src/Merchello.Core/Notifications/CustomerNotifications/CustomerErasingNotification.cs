using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.CustomerNotifications;

/// <summary>
/// Cancelable notification published before GDPR customer erasure / anonymization runs.
/// Handlers may inspect compliance preconditions or cancel erasure.
/// </summary>
public class CustomerErasingNotification(
    Customer customer,
    EraseCustomerParameters parameters)
    : MerchelloCancelableNotification<Customer>(customer)
{
    public Customer Customer => Entity;

    public EraseCustomerParameters Parameters { get; } = parameters;

    /// <inheritdoc />
    public override bool FailClosedOnHandlerError => true;
}
