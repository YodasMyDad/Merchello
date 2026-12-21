using Merchello.Core.Shared.Services.Models;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// DTO for structured PDF layout and branding settings on a document template.
/// </summary>
public class DocumentTemplatePdfSettingsDto
{
    public PdfPageSize PaperSize { get; set; } = PdfPageSize.A4;
    public bool ShowLogo { get; set; } = true;
    public Guid? LogoMediaKey { get; set; }
    public string? DocumentTitle { get; set; }
    public string? CustomHeaderText { get; set; }
    public string? TaxRegistrationNumber { get; set; }
    public bool ShowTaxRegistrationNumber { get; set; } = true;
    public bool ShowStatusStamp { get; set; } = true;
    public string? BankDetails { get; set; }
    public string? CustomFooterText { get; set; }
    public string? AccentColorHex { get; set; }
    public bool ShowSkuColumn { get; set; } = true;
    public bool ShowQuantityColumn { get; set; } = true;
    public bool ShowUnitPriceColumn { get; set; } = true;
    public bool ShowLineTotalColumn { get; set; } = true;
    public bool ShowTaxColumn { get; set; }
    public bool ShowAddresses { get; set; } = true;
    public bool ShowOrderMeta { get; set; } = true;
    public bool ShowTotals { get; set; } = true;
}
