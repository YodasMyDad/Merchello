using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.GiftCards.Dtos;

public class ReloadGiftCardDto
{
    [Range(0.01, 1000000)]
    public decimal Amount { get; set; }

    public string? Description { get; set; }
}
