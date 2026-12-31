namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// A member of staff allows another payment.
/// </summary>
public class AllowAnotherPaymentDto
{
    /// <summary>
    /// The hold that the person was shown.
    /// </summary>
    public string HoldId { get; init; } = string.Empty;
}
