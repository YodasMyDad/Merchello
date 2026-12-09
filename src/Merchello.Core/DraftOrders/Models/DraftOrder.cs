using Merchello.Core.Customers.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DraftOrders.Models;

/// <summary>
/// Represents a backoffice quote or draft order prior to customer payment/confirmation.
/// Converts atomically to a finalized Invoice + Order only when paid or explicitly converted.
/// </summary>
public class DraftOrder
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public Guid? StoreId { get; set; }
    public string DraftNumber { get; set; } = string.Empty;
    public DraftOrderStatus Status { get; set; } = DraftOrderStatus.Open;

    // Customer & Addresses
    public Guid? CustomerId { get; set; }
    public virtual Customer? Customer { get; set; }
    public string? CustomerEmail { get; set; }
    public Address BillingAddress { get; set; } = new();
    public Address ShippingAddress { get; set; } = new();
    public bool ShippingSameAsBilling { get; set; } = true;

    // Currency & Tax
    public string CurrencyCode { get; set; } = "USD";
    public string CurrencySymbol { get; set; } = "$";
    public string StoreCurrencyCode { get; set; } = "USD";
    public bool TaxExempt { get; set; }

    // Shipping & Discount Overrides
    public Guid? SelectedShippingOptionId { get; set; }
    public string? ShippingName { get; set; }
    public decimal ShippingAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public string? DiscountDescription { get; set; }

    // Calculated Totals (in draft currency)
    public decimal SubTotal { get; set; }
    public decimal Tax { get; set; }
    public decimal Total { get; set; }

    // Optional Timed Inventory Hold
    public bool ReserveInventory { get; set; }
    public DateTime? ReserveInventoryUntilUtc { get; set; }

    // Expiring Payment Link
    public string? PaymentLinkToken { get; set; }
    public string? PaymentLinkUrl { get; set; }
    public DateTime? PaymentLinkExpiresAtUtc { get; set; }
    public string? PaymentLinkLandingUrl { get; set; }

    // Conversion Reference
    public Guid? ConvertedInvoiceId { get; set; }
    public string? PurchaseOrder { get; set; }
    public string? Notes { get; set; }
    public string? CreatedBy { get; set; }

    public virtual List<DraftOrderLineItem> LineItems { get; set; } = [];
    public Dictionary<string, object> ExtendedData { get; set; } = [];

    /// <summary>
    /// Total item quantity across all draft line items (computed, not mapped).
    /// </summary>
    public int TotalItemCount => LineItems.Sum(li => li.Quantity);

    public DateTime DateCreated { get; set; } = DateTime.UtcNow;
    public DateTime DateUpdated { get; set; } = DateTime.UtcNow;
}
