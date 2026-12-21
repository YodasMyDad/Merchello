namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Request to change the "save payment method" choice on the checkout's current payment session without
/// creating a new one (so a card that has already been typed stays in the form).
/// </summary>
public class UpdatePaymentSessionVaultDto
{
    /// <summary>
    /// The payment provider alias of the current session.
    /// </summary>
    public string? ProviderAlias { get; set; }

    /// <summary>
    /// The payment method alias of the current session.
    /// </summary>
    public string? MethodAlias { get; set; }

    /// <summary>
    /// The provider session identifier returned when the session was created.
    /// </summary>
    public string? SessionId { get; set; }

    /// <summary>
    /// Whether the shopper wants the payment method saved for future purchases.
    /// </summary>
    public bool SavePaymentMethod { get; set; }
}
