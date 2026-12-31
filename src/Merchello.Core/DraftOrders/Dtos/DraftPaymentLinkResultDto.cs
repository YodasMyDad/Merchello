namespace Merchello.Core.DraftOrders.Dtos;

public class DraftPaymentLinkResultDto
{
    public Guid DraftOrderId { get; set; }
    public string DraftNumber { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public string PaymentLinkUrl { get; set; } = string.Empty;
    public string? CustomLandingUrl { get; set; }
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>What staff must know before they send the link, such as a tax that is only an estimate.</summary>
    public List<string> Warnings { get; set; } = [];
}
