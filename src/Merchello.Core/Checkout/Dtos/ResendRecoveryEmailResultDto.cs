namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Result DTO for manually resending an abandoned checkout recovery email.
/// </summary>
public class ResendRecoveryEmailResultDto
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public int RecoveryEmailsSent { get; set; }
    public Guid? DeliveryId { get; set; }
}
