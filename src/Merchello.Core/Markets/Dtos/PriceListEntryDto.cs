namespace Merchello.Core.Markets.Dtos;

public class PriceListEntryDto
{
    public Guid Id { get; set; }
    public Guid PriceListId { get; set; }
    public Guid ProductId { get; set; }
    public string? ProductName { get; set; }
    public string? ProductSku { get; set; }
    public string CurrencyCode { get; set; } = "USD";
    public decimal Price { get; set; }
    public decimal? CompareAtPrice { get; set; }
    public int MinQuantity { get; set; } = 1;
    public bool? PricesIncludeTax { get; set; }
}
