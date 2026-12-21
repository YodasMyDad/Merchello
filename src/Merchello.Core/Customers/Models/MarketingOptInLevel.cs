namespace Merchello.Core.Customers.Models;

/// <summary>
/// Tracks how marketing consent was obtained or confirmed for GDPR/PECR audit compliance.
/// </summary>
public enum MarketingOptInLevel
{
    /// <summary>
    /// Legacy or unspecified opt-in level (or not opted in).
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// Single opt-in recorded directly (e.g., checkout checkbox, account portal, or merchant edit).
    /// </summary>
    SingleOptIn = 10,

    /// <summary>
    /// Confirmed double opt-in verified via signed email confirmation link.
    /// </summary>
    ConfirmedOptIn = 20,

    /// <summary>
    /// Double opt-in requested and awaiting email confirmation.
    /// <see cref="Customer.AcceptsMarketing"/> remains <c>false</c> until confirmed.
    /// </summary>
    PendingConfirmation = 30
}
