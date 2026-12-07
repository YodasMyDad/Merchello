namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Discount usage entry in a DSAR export.
/// </summary>
public class DsarDiscountUsageDto
{
    public Guid Id { get; set; }

    public Guid DiscountId { get; set; }

    public string? DiscountName { get; set; }

    public string? DiscountCode { get; set; }

    public Guid InvoiceId { get; set; }

    public decimal Amount { get; set; }

    public DateTime DateCreatedUtc { get; set; }
}
