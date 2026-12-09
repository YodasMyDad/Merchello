using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Discounts.Models;

/// <summary>
/// Individual unique coupon code belonging to a bulk coupon code pool on a Discount.
/// </summary>
public class DiscountCouponCode
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public Guid? StoreId { get; set; }
    public Guid DiscountId { get; set; }
    public virtual Discount? Discount { get; set; }

    public string Code { get; set; } = string.Empty;
    public string? BatchName { get; set; }
    public int MaxRedemptions { get; set; } = 1;
    public int RedemptionCount { get; set; }
    public Guid? RedeemedByCustomerId { get; set; }
    public Guid? RedeemedInvoiceId { get; set; }
    public DateTime? RedeemedAtUtc { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public bool IsRevoked { get; set; }
    public DateTime DateCreated { get; set; } = DateTime.UtcNow;
}
