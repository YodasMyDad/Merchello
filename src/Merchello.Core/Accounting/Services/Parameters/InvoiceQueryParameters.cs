namespace Merchello.Core.Accounting.Services.Parameters;

/// <summary>
/// Query parameters for filtering and paging invoices
/// </summary>
public class InvoiceQueryParameters
{
    /// <summary>
    /// Current page number (1-based)
    /// </summary>
    public int CurrentPage { get; set; } = 1;

    /// <summary>
    /// Number of items per page
    /// </summary>
    public int AmountPerPage { get; set; } = 50;

    /// <summary>
    /// Whether to use no-tracking queries for better performance
    /// </summary>
    public bool NoTracking { get; set; } = true;

    /// <summary>
    /// Sort order for results
    /// </summary>
    public InvoiceOrderBy OrderBy { get; set; } = InvoiceOrderBy.DateDesc;

    /// <summary>
    /// Filter by payment status (paid/unpaid)
    /// </summary>
    public InvoicePaymentStatusFilter? PaymentStatusFilter { get; set; }

    /// <summary>
    /// Filter by fulfillment status (fulfilled/unfulfilled)
    /// </summary>
    public InvoiceFulfillmentStatusFilter? FulfillmentStatusFilter { get; set; }

    /// <summary>
    /// Search text to filter invoices. Searches across:
    /// - Invoice number and purchase order
    /// - When <see cref="CanSearchCustomerEmail"/> is true, billing/shipping address name, postal code, and email
    /// </summary>
    public string? Search { get; set; }

    /// <summary>
    /// When false, restricts <see cref="Search"/> to non-PII fields (invoice number and purchase order)
    /// so callers without customer-read permission cannot probe masked customer emails/names.
    /// Defaults to true for backoffice callers.
    /// </summary>
    public bool CanSearchCustomerEmail { get; init; } = true;

    /// <summary>
    /// Filter by specific customer ID
    /// </summary>
    public Guid? CustomerId { get; set; }

    /// <summary>
    /// Filter by sales channel (e.g., "Online Store", "POS")
    /// </summary>
    public string? Channel { get; set; }

    /// <summary>
    /// Filter by source type (e.g., "web", "ucp", "api", "pos").
    /// Use <see cref="Constants.InvoiceSources"/> for well-known values.
    /// </summary>
    public string? SourceType { get; set; }

    /// <summary>
    /// Filter invoices created on or after this date
    /// </summary>
    public DateTime? DateFrom { get; set; }

    /// <summary>
    /// Filter invoices created on or before this date
    /// </summary>
    public DateTime? DateTo { get; set; }

    /// <summary>
    /// Whether to include soft-deleted invoices in results.
    /// Defaults to false (deleted invoices are excluded).
    /// </summary>
    public bool IncludeDeleted { get; set; }

    /// <summary>
    /// Filter by cancellation status.
    /// Defaults to All (both cancelled and non-cancelled invoices).
    /// </summary>
    public InvoiceCancellationStatusFilter CancellationStatusFilter { get; set; } = InvoiceCancellationStatusFilter.All;

    /// <summary>
    /// Filter by archive status (Active, Archived, or All).
    /// Defaults to Active (excludes archived orders from active queues).
    /// </summary>
    public InvoiceArchiveStatusFilter ArchiveStatusFilter { get; set; } = InvoiceArchiveStatusFilter.Active;

    /// <summary>
    /// Filter invoices containing at least one order assigned to this custom order status ID.
    /// </summary>
    public Guid? CustomOrderStatusId { get; set; }

    /// <summary>
    /// Filter invoices containing at least one order assigned to this warehouse ID.
    /// </summary>
    public Guid? WarehouseId { get; set; }

    /// <summary>
    /// Filter invoices having at least one payment recorded through this payment provider alias (e.g., "stripe").
    /// </summary>
    public string? PaymentProviderAlias { get; set; }

    /// <summary>
    /// Filter invoices by 3-letter ISO currency code (e.g., "USD", "GBP").
    /// </summary>
    public string? CurrencyCode { get; set; }

    /// <summary>
    /// Filter invoices carrying this exact tag (case-insensitive).
    /// </summary>
    public string? Tag { get; set; }
}

