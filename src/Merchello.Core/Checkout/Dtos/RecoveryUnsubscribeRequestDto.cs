namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Request DTO for unsubscribing from abandoned-cart recovery emails via signed token.
/// </summary>
public class RecoveryUnsubscribeRequestDto
{
    public string? Token { get; set; }
}
