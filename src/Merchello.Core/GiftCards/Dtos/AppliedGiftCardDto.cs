using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.GiftCards.Dtos;

public class AppliedGiftCardDto
{
    public Guid GiftCardId { get; set; }
    public string MaskedCode { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = "USD";
    public GiftCardType CardType { get; set; } = GiftCardType.Digital;
    public bool IsStoreCredit => CardType == GiftCardType.StoreCredit;
    public decimal AppliedAmount { get; set; }
    public string FormattedAppliedAmount { get; set; } = string.Empty;
    public decimal AvailableBalance { get; set; }
    public string FormattedAvailableBalance { get; set; } = string.Empty;
}
