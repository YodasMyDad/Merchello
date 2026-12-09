namespace Merchello.Core.GiftCards.Services.Parameters;

public class ReloadGiftCardParameters
{
    public Guid GiftCardId { get; set; }
    public decimal Amount { get; set; }
    public string? Description { get; set; }
    public string? TransactionReference { get; set; }
    public string? PerformedBy { get; set; }
}
