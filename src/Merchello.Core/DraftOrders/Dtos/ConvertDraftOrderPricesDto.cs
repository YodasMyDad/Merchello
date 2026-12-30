using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.DraftOrders.Dtos;

/// <summary>
/// Catalogue prices that staff want to put in a draft order.
/// </summary>
public class ConvertDraftOrderPricesDto
{
    /// <summary>The currency of <see cref="Prices"/>, as an ISO code.</summary>
    [Required]
    public string CurrencyCode { get; set; } = string.Empty;

    [Required]
    [MaxLength(1000)]
    public List<decimal> Prices { get; set; } = [];
}
