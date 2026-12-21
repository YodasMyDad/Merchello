namespace Merchello.Core.Payments.Models;

/// <summary>
/// Result of changing the "save this payment method" choice on an existing payment session.
/// </summary>
public class PaymentSessionVaultUpdateResult
{
    /// <summary>
    /// Whether the session now reflects the requested choice.
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// Why the session could not be updated.
    /// </summary>
    public string? ErrorMessage { get; init; }

    public static PaymentSessionVaultUpdateResult Succeeded() => new() { Success = true };

    public static PaymentSessionVaultUpdateResult Failed(string errorMessage) =>
        new() { Success = false, ErrorMessage = errorMessage };
}
