using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.BackInStock.Dtos;

/// <summary>
/// Public storefront request payload to join a product variant's Back-in-Stock Waitlist.
/// </summary>
public class SubscribeBackInStockDto
{
    [Required]
    public Guid ProductId { get; set; }

    [Required]
    [MaxLength(254)]
    public string Email { get; set; } = string.Empty;

    [MaxLength(20)]
    public string? Culture { get; set; }

    /// <summary>
    /// Optional hidden anti-bot honeypot field. Must remain empty for legitimate submissions.
    /// </summary>
    [MaxLength(200)]
    public string? Website { get; set; }
}
