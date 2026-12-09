namespace Merchello.Core.GiftCards.Dtos;

public class CheckGiftCardBalanceResultDto
{
    public bool IsValid { get; set; }
    public string? MaskedCode { get; set; }
    public decimal? CurrentBalance { get; set; }
    public string? CurrencyCode { get; set; }
    public DateTime? ExpirationDate { get; set; }
    public string? ErrorMessage { get; set; }
}
