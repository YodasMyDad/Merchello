namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Result of changing the "save payment method" choice on the checkout's current payment session.
/// </summary>
public class UpdatePaymentSessionVaultResultDto
{
    /// <summary>
    /// Whether the existing session was updated. When false the client creates a fresh session instead.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// Why the session could not be updated in place.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// The choice the session now carries (false when the shopper is not eligible to save payment methods).
    /// </summary>
    public bool SavePaymentMethod { get; set; }
}
