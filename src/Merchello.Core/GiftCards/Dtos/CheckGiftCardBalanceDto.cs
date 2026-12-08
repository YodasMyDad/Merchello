using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.GiftCards.Dtos;

public class CheckGiftCardBalanceDto
{
    [Required]
    public string Code { get; set; } = string.Empty;

    public string? Pin { get; set; }
}
