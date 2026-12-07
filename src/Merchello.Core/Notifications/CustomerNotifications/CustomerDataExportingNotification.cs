using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.CustomerNotifications;

/// <summary>
/// Cancelable notification published before a GDPR DSAR data export is assembled for a customer.
/// </summary>
public class CustomerDataExportingNotification(
    Customer customer,
    ExportCustomerDataParameters parameters)
    : MerchelloCancelableNotification<Customer>(customer)
{
    public Customer Customer => Entity;

    public ExportCustomerDataParameters Parameters { get; } = parameters;
}
