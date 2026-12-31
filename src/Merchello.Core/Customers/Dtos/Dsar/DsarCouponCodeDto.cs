namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// DSAR representation of a one-time coupon code the customer redeemed.
/// </summary>
public class DsarCouponCodeDto
{
    public Guid Id { get; set; }

    public Guid DiscountId { get; set; }

    public string? DiscountName { get; set; }

    public string Code { get; set; } = string.Empty;

    public Guid? RedeemedInvoiceId { get; set; }

    public DateTime? RedeemedAtUtc { get; set; }
}
