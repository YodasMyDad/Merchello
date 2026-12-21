namespace Merchello.Core.Customers.Models;

/// <summary>
/// Outcome status for validating or completing a customer account activation claim token.
/// </summary>
public enum CustomerAccountActivationStatus
{
    Valid = 0,
    Activated = 1,
    MissingToken = 2,
    Invalid = 3,
    Expired = 4,
    Superseded = 5,
    AlreadyActivated = 6,
    MemberAlreadyExists = 7,
    PasswordInvalid = 8,
    Error = 9
}
