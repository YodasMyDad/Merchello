namespace Merchello.Core.GiftCards.Dtos;

public class GiftCardCheckoutResultDto
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public List<AppliedGiftCardDto> AppliedGiftCards { get; set; } = [];
    public decimal GiftCardTotal { get; set; }
    public string FormattedGiftCardTotal { get; set; } = string.Empty;
    public decimal RemainingBalanceDue { get; set; }
    public string FormattedRemainingBalanceDue { get; set; } = string.Empty;
    public bool IsFullyCoveredByGiftCards { get; set; }
    public AvailableStoreCreditDto? AvailableStoreCredit { get; set; }
}
