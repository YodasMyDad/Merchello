using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.GiftCards.Dtos;

public class ApplyGiftCardDto
{
    [Required]
    public string Code { get; set; } = string.Empty;

    public string? Pin { get; set; }

    /// <summary>
    /// Optional explicit amount to apply; null applies up to full available balance / remaining basket total.
    /// </summary>
    public decimal? Amount { get; set; }
}
