using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.GiftCards.Dtos;

public class AdjustGiftCardBalanceDto
{
    public decimal DeltaAmount { get; set; }

    [Required]
    public string Reason { get; set; } = string.Empty;
}
