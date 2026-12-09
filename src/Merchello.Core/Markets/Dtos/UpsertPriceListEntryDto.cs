using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.Markets.Dtos;

public class UpsertPriceListEntryDto
{
    [Required]
    public Guid ProductId { get; set; }

    [Required]
    [MaxLength(3)]
    public string CurrencyCode { get; set; } = "USD";

    public decimal Price { get; set; }

    public decimal? CompareAtPrice { get; set; }

    public int MinQuantity { get; set; } = 1;

    public bool? PricesIncludeTax { get; set; }
}
