namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Request DTO for voiding/releasing an authorized payment.
/// </summary>
public class VoidPaymentDto
{
    /// <summary>
    /// Optional reason for voiding the authorization.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>
    /// When true, voids the authorization locally without invoking the external payment provider.
    /// </summary>
    public bool IsManualVoid { get; set; }
}
