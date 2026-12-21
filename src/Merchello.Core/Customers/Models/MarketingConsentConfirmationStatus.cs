namespace Merchello.Core.Customers.Models;

/// <summary>
/// Structured outcome status for processing a signed marketing double-opt-in confirmation token.
/// </summary>
public enum MarketingConsentConfirmationStatus
{
    Invalid = 0,
    MissingToken = 10,
    Expired = 20,
    Superseded = 30,
    Confirmed = 40,
    AlreadyConfirmed = 50
}
