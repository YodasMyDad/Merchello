namespace Merchello.Core.GiftCards.Services.Parameters;

public class AdjustGiftCardBalanceParameters
{
    public Guid GiftCardId { get; set; }
    public decimal DeltaAmount { get; set; }
    public required string Reason { get; set; }
    public string? PerformedBy { get; set; }
}
