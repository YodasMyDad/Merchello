namespace Merchello.Core.DraftOrders.Services.Parameters;

public class GenerateDraftPaymentLinkParameters
{
    public Guid DraftOrderId { get; set; }
    public int ExpiryMinutes { get; set; } = 1440;
    public string? CustomLandingUrl { get; set; }
    public string? BaseOriginUrl { get; set; }
}
