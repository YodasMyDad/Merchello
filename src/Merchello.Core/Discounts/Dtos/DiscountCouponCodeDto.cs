namespace Merchello.Core.Discounts.Dtos;

public class DiscountCouponCodeDto
{
    public Guid Id { get; set; }
    public Guid DiscountId { get; set; }
    public string Code { get; set; } = string.Empty;
    public string? BatchName { get; set; }
    public int MaxRedemptions { get; set; }
    public int RedemptionCount { get; set; }
    public Guid? RedeemedByCustomerId { get; set; }
    public Guid? RedeemedInvoiceId { get; set; }
    public DateTime? RedeemedAtUtc { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public bool IsRevoked { get; set; }
    public DateTime DateCreated { get; set; }
}
