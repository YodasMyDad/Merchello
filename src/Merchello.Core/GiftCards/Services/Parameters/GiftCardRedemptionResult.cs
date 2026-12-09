using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.GiftCards.Services.Parameters;

public class GiftCardRedemptionResult
{
    public bool Success { get; set; }
    public GiftCard? GiftCard { get; set; }
    public GiftCardTransaction? Transaction { get; set; }
    public decimal AmountRedeemed { get; set; }
    public decimal RemainingBalance { get; set; }
    public string? ErrorMessage { get; set; }

    public static GiftCardRedemptionResult Failed(string errorMessage) => new()
    {
        Success = false,
        ErrorMessage = errorMessage
    };
}
