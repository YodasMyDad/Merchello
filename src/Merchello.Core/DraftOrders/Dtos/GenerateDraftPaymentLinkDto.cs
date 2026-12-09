namespace Merchello.Core.DraftOrders.Dtos;

public class GenerateDraftPaymentLinkDto
{
    public int ExpiryMinutes { get; set; } = 1440;
    public string? CustomLandingUrl { get; set; }
}
