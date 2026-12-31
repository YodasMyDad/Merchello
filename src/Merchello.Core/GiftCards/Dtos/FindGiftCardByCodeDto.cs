using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.GiftCards.Dtos;

/// <summary>
/// Looks a gift card up by its full code. It is sent in the body, because URLs end up in logs.
/// </summary>
public class FindGiftCardByCodeDto
{
    [Required]
    public string Code { get; set; } = string.Empty;
}
