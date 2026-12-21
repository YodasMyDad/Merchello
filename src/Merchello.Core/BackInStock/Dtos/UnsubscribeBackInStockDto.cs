using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.BackInStock.Dtos;

/// <summary>
/// Public storefront request payload to unsubscribe from a Back-in-Stock Waitlist using a signed token.
/// </summary>
public class UnsubscribeBackInStockDto
{
    [Required]
    [MaxLength(1000)]
    public string Token { get; set; } = string.Empty;
}
