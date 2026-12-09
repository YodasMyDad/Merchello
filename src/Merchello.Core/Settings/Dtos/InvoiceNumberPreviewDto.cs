namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Live preview of an invoice number template for Backoffice Settings UI.
/// </summary>
public class InvoiceNumberPreviewDto
{
    public string Preview { get; set; } = string.Empty;

    public string? NormalizedTemplate { get; set; }
}
