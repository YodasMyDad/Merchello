using Merchello.Core.Customers.Models;
using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.CustomerNotifications;

/// <summary>
/// Notification published when a merchant sends an account activation invitation
/// to a migrated or unlinked customer so they can set a password and claim their account.
/// </summary>
public class CustomerAccountActivationRequestedNotification(
    Customer customer,
    string activationToken,
    string activationUrl,
    DateTime expiresUtc,
    Guid? storeId = null) : MerchelloNotification
{
    /// <summary>
    /// The customer receiving the account activation invitation.
    /// </summary>
    public Customer Customer { get; } = customer;

    /// <summary>
    /// The signed single-use activation claim token.
    /// </summary>
    public string ActivationToken { get; } = activationToken;

    /// <summary>
    /// Full storefront activation URL sent to the customer.
    /// </summary>
    public string ActivationUrl { get; } = activationUrl;

    /// <summary>
    /// UTC timestamp when the activation link expires.
    /// </summary>
    public DateTime ExpiresUtc { get; } = expiresUtc;

    /// <summary>
    /// Optional store identifier used for store-scoped email branding and delivery.
    /// </summary>
    public Guid? StoreId { get; } = storeId;

    /// <summary>
    /// Customer email address (convenience property for email templates/tokens).
    /// </summary>
    public string CustomerEmail => Customer.Email;

    /// <summary>
    /// Customer display name (convenience property for email templates/tokens).
    /// </summary>
    public string CustomerName => $"{Customer.FirstName} {Customer.LastName}".Trim();
}
