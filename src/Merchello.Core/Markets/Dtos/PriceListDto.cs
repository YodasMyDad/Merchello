namespace Merchello.Core.Markets.Dtos;

public class PriceListDto
{
    public Guid Id { get; set; }
    public Guid? StoreId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = "USD";
    public bool? PricesIncludeTax { get; set; }
    public int Priority { get; set; } = 1000;
    public bool IsActive { get; set; } = true;
    public DateTime? StartsAtUtc { get; set; }
    public DateTime? EndsAtUtc { get; set; }
    public List<PriceListAssignmentDto> Assignments { get; set; } = [];
    public List<PriceListEntryDto> Entries { get; set; } = [];
    public DateTime DateCreatedUtc { get; set; }
    public DateTime DateUpdatedUtc { get; set; }
}
