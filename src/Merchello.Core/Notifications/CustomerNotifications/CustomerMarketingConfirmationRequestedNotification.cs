using Merchello.Core.Customers.Models;
using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.CustomerNotifications;

/// <summary>
/// Notification published when a customer opts in to marketing under double-opt-in mode
/// and must confirm their subscription via a signed email link.
/// </summary>
public class CustomerMarketingConfirmationRequestedNotification(
    Customer customer,
    string confirmationToken,
    string confirmationUrl,
    DateTime expiresUtc) : MerchelloNotification
{
    /// <summary>
    /// The customer requesting marketing opt-in confirmation.
    /// </summary>
    public Customer Customer { get; } = customer;

    /// <summary>
    /// The signed confirmation token.
    /// </summary>
    public string ConfirmationToken { get; } = confirmationToken;

    /// <summary>
    /// Full confirmation URL sent to the customer.
    /// </summary>
    public string ConfirmationUrl { get; } = confirmationUrl;

    /// <summary>
    /// UTC timestamp when the confirmation link expires.
    /// </summary>
    public DateTime ExpiresUtc { get; } = expiresUtc;

    /// <summary>
    /// Customer email address (convenience property for email templates/tokens).
    /// </summary>
    public string CustomerEmail => Customer.Email;

    /// <summary>
    /// Customer display name (convenience property for email templates/tokens).
    /// </summary>
    public string CustomerName => $"{Customer.FirstName} {Customer.LastName}".Trim();
}
