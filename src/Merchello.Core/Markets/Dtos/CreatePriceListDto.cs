using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.Markets.Dtos;

public class CreatePriceListDto
{
    [Required]
    [MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(100)]
    public string? Alias { get; set; }

    [Required]
    [MaxLength(3)]
    public string CurrencyCode { get; set; } = "USD";

    public bool? PricesIncludeTax { get; set; }

    public int Priority { get; set; } = 1000;

    public bool IsActive { get; set; } = true;

    public DateTime? StartsAtUtc { get; set; }

    public DateTime? EndsAtUtc { get; set; }

    public List<PriceListAssignmentInputDto> Assignments { get; set; } = [];
}
