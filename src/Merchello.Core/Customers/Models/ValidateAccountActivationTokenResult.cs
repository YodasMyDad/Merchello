namespace Merchello.Core.Customers.Models;

/// <summary>
/// Read-only validation result for an account activation claim token.
/// </summary>
public class ValidateAccountActivationTokenResult
{
    public bool IsValid { get; init; }
    public CustomerAccountActivationStatus Status { get; init; }
    public string? ErrorMessage { get; init; }
    public string? MaskedEmail { get; init; }
    public DateTime? ExpiresUtc { get; init; }
}
