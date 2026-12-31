using Merchello.Core.Payments.Models;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Order list item for the orders grid view
/// </summary>
public class OrderListItemDto
{
    public Guid Id { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public DateTime DateCreated { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string Channel { get; set; } = string.Empty;

    /// <summary>
    /// Source type identifier (e.g., "web", "ucp", "api", "pos").
    /// </summary>
    public string? SourceType { get; set; }

    /// <summary>
    /// Source name/label for display (e.g., agent name, API key name).
    /// </summary>
    public string? SourceName { get; set; }

    /// <summary>
    /// Presentment currency (invoice currency).
    /// </summary>
    public string CurrencyCode { get; set; } = string.Empty;
    public string CurrencySymbol { get; set; } = string.Empty;

    /// <summary>
    /// Store currency snapshot for reporting/admin display.
    /// </summary>
    public string StoreCurrencyCode { get; set; } = string.Empty;
    public string StoreCurrencySymbol { get; set; } = string.Empty;

    public decimal Total { get; set; }
    public decimal? TotalInStoreCurrency { get; set; }
    public decimal BalanceDue { get; set; }
    public decimal? BalanceDueInStoreCurrency { get; set; }
    public bool IsMultiCurrency { get; set; }
    public InvoicePaymentStatus PaymentStatus { get; set; }
    public string PaymentStatusDisplay { get; set; } = string.Empty;
    public string PaymentStatusCssClass { get; set; } = "unpaid";
    public string FulfillmentStatus { get; set; } = string.Empty;
    public string FulfillmentStatusCssClass { get; set; } = string.Empty;
    public bool IsCancelled { get; set; }
    public int ItemCount { get; set; }
    public string DeliveryStatus { get; set; } = string.Empty;

    /// <summary>
    /// Payment due date for account customers with payment terms.
    /// Null means payment is due immediately.
    /// </summary>
    public DateTime? DueDate { get; set; }

    /// <summary>
    /// Whether the invoice is overdue (DueDate has passed and money is still asked for).
    /// Computed at mapping time.
    /// </summary>
    public bool IsOverdue { get; set; }

    /// <summary>
    /// Days until due date (negative if overdue).
    /// Computed at mapping time.
    /// </summary>
    public int? DaysUntilDue { get; set; }

    /// <summary>
    /// Maximum fraud/risk score across all payments (0-100 scale). Null if no risk data.
    /// </summary>
    public decimal? MaxRiskScore { get; set; }

    /// <summary>
    /// Source of the maximum risk score (e.g., "stripe-radar").
    /// </summary>
    public string? MaxRiskScoreSource { get; set; }

    /// <summary>
    /// Risk level classification: "high", "medium", "low", "minimal", or null.
    /// Calculated by backend from MaxRiskScore.
    /// </summary>
    public string? RiskLevel { get; set; }

    /// <summary>
    /// Whether the customer has exceeded their credit limit.
    /// Computed dynamically when loading orders.
    /// </summary>
    public bool CreditLimitExceeded { get; set; }

    /// <summary>
    /// Custom order sub-status ID from the primary fulfillment order, if assigned.
    /// </summary>
    public Guid? CustomOrderStatusId { get; set; }

    /// <summary>
    /// Custom order sub-status alias from the primary fulfillment order, if assigned.
    /// </summary>
    public string? CustomOrderStatusAlias { get; set; }

    /// <summary>
    /// Custom order sub-status display name from the primary fulfillment order, if assigned.
    /// </summary>
    public string? CustomOrderStatusName { get; set; }

    /// <summary>
    /// Custom order sub-status badge hex color from the primary fulfillment order, if assigned.
    /// </summary>
    public string? CustomOrderStatusColorHex { get; set; }

    /// <summary>
    /// Store ID owning this invoice (null for legacy single-store rows owned by the default store).
    /// </summary>
    public Guid? StoreId { get; set; }

    /// <summary>
    /// Store key owning this invoice (populated in multi-store environments for All Stores table badges).
    /// </summary>
    public string? StoreKey { get; set; }

    /// <summary>
    /// Display name of the store owning this invoice.
    /// </summary>
    public string? StoreName { get; set; }

    /// <summary>
    /// Merchant tags assigned to this order/invoice.
    /// </summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// Whether this order/invoice has been archived.
    /// </summary>
    public bool IsArchived { get; set; }

    /// <summary>
    /// UTC timestamp when this order/invoice was archived.
    /// </summary>
    public DateTime? ArchivedAtUtc { get; set; }

    /// <summary>
    /// Whether the customer marked this order as a gift.
    /// </summary>
    public bool IsGift { get; set; }

    /// <summary>
    /// Whether the customer attached an order note or delivery instructions.
    /// </summary>
    public bool HasCustomerNote { get; set; }
}
