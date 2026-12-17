using Merchello.Core.Locality.Dtos;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Invoice and order history entry in a DSAR export package.
/// </summary>
public class DsarInvoiceDto
{
    public Guid Id { get; set; }

    public string InvoiceNumber { get; set; } = string.Empty;

    public string Channel { get; set; } = string.Empty;

    public string? PurchaseOrder { get; set; }

    public string? CustomerNote { get; set; }

    public string? DeliveryInstructions { get; set; }

    public bool IsGift { get; set; }

    public string? GiftMessage { get; set; }

    public string CurrencyCode { get; set; } = string.Empty;

    public decimal SubTotal { get; set; }

    public decimal Discount { get; set; }

    public decimal Tax { get; set; }

    public decimal Total { get; set; }

    public bool IsCancelled { get; set; }

    public DateTime? DueDateUtc { get; set; }

    public DateTime DateCreatedUtc { get; set; }

    public AddressDto BillingAddress { get; set; } = new();

    public AddressDto ShippingAddress { get; set; } = new();

    public List<DsarOrderDto> Orders { get; set; } = [];

    public List<DsarPaymentDto> Payments { get; set; } = [];

    public List<DsarInvoiceNoteDto> Notes { get; set; } = [];
}
