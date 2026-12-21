using Merchello.Core.Shared.Services.Models;

namespace Merchello.Core.Accounting.Models;

/// <summary>
/// Structured PDF layout and branding settings persisted on a <see cref="DocumentTemplate"/>.
/// All nullable fields inherit from Store Settings when omitted so legacy/null rows upgrade seamlessly.
/// </summary>
public class DocumentTemplatePdfSettings
{
    /// <summary>
    /// Paper size for generated PDF pages (defaults to A4).
    /// </summary>
    public PdfPageSize PaperSize { get; set; } = PdfPageSize.A4;

    /// <summary>
    /// Whether to display the store or template logo in the header.
    /// </summary>
    public bool ShowLogo { get; set; } = true;

    /// <summary>
    /// Optional Umbraco Media Key overriding Store Settings logo for this template.
    /// </summary>
    public Guid? LogoMediaKey { get; set; }

    /// <summary>
    /// Optional custom document heading (e.g., "TAX INVOICE", "DELIVERY NOTE"). Defaults to the built-in title.
    /// </summary>
    public string? DocumentTitle { get; set; }

    /// <summary>
    /// Optional custom header message rendered under the header divider (supports {{token}} syntax).
    /// </summary>
    public string? CustomHeaderText { get; set; }

    /// <summary>
    /// Optional VAT / GST / Tax registration number override (falls back to Store Settings when blank).
    /// </summary>
    public string? TaxRegistrationNumber { get; set; }

    /// <summary>
    /// Whether to display the VAT / Tax registration number when configured.
    /// </summary>
    public bool ShowTaxRegistrationNumber { get; set; } = true;

    /// <summary>
    /// Whether to render the payment status stamp (PAID / UNPAID / CANCELLED) on invoices.
    /// </summary>
    public bool ShowStatusStamp { get; set; } = true;

    /// <summary>
    /// Optional bank transfer / remittance instructions rendered on invoices and custom documents.
    /// </summary>
    public string? BankDetails { get; set; }

    /// <summary>
    /// Optional footer notes override (falls back to Store Settings DocumentFooterNotes when blank; supports {{token}} syntax).
    /// </summary>
    public string? CustomFooterText { get; set; }

    /// <summary>
    /// Optional hex accent color (e.g., "#1f2937") applied to table headers and accents.
    /// </summary>
    public string? AccentColorHex { get; set; }

    /// <summary>
    /// Show the SKU column in line-item tables.
    /// </summary>
    public bool ShowSkuColumn { get; set; } = true;

    /// <summary>
    /// Show the Quantity column in line-item tables.
    /// </summary>
    public bool ShowQuantityColumn { get; set; } = true;

    /// <summary>
    /// Show the Unit Price column in invoice tables.
    /// </summary>
    public bool ShowUnitPriceColumn { get; set; } = true;

    /// <summary>
    /// Show the Line Total column in invoice/priced packing slip tables.
    /// </summary>
    public bool ShowLineTotalColumn { get; set; } = true;

    /// <summary>
    /// Show the Tax Rate (%) column in invoice tables.
    /// </summary>
    public bool ShowTaxColumn { get; set; }

    /// <summary>
    /// Show Billing / Shipping address blocks.
    /// </summary>
    public bool ShowAddresses { get; set; } = true;

    /// <summary>
    /// Show order/invoice metadata header lines (invoice #, date, PO #, due date, warehouse, shipping method).
    /// </summary>
    public bool ShowOrderMeta { get; set; } = true;

    /// <summary>
    /// Show the totals breakdown block (subtotal, discount, shipping, payment fee, tax, total).
    /// </summary>
    public bool ShowTotals { get; set; } = true;
}
