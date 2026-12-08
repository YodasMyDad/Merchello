using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.Discounts.Dtos;

public class GenerateBulkCouponCodesDto
{
    [Range(1, 5000)]
    public int Count { get; set; } = 50;

    public string? Prefix { get; set; }
    public int CodeLength { get; set; } = 8;
    public string? BatchName { get; set; }
    public int MaxRedemptions { get; set; } = 1;
    public DateTime? ExpiresAtUtc { get; set; }
}
