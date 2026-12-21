using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.GiftCards.Services.Parameters;

public class CheckGiftCardBalanceResult
{
    public bool IsValid { get; set; }
    public Guid? GiftCardId { get; set; }
    public string? MaskedCode { get; set; }
    public decimal CurrentBalance { get; set; }
    public string? CurrencyCode { get; set; }
    public GiftCardStatus? Status { get; set; }
    public GiftCardType CardType { get; set; } = GiftCardType.Digital;
    public DateTime? ExpirationDate { get; set; }
    public string? ErrorMessage { get; set; }

    public static CheckGiftCardBalanceResult Invalid(string message) => new()
    {
        IsValid = false,
        ErrorMessage = message
    };
}
