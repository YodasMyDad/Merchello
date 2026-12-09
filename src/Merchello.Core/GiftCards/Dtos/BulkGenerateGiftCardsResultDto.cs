namespace Merchello.Core.GiftCards.Dtos;

public class BulkGenerateGiftCardsResultDto
{
    public string BatchNumber { get; set; } = string.Empty;
    public int GeneratedCount { get; set; }
    public List<GiftCardDetailDto> GiftCards { get; set; } = [];
}
