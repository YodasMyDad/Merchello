namespace Merchello.Core.DigitalProducts.Services.Parameters;

/// <summary>
/// Parameters for creating download links for an invoice's digital products.
/// </summary>
public class CreateDownloadLinksParameters
{
    /// <summary>
    /// The invoice to create download links for.
    /// </summary>
    public required Guid InvoiceId { get; init; }

    /// <summary>
    /// Optional override for download link expiry in days (0 = never expires).
    /// When null, uses the product setting or global default.
    /// </summary>
    public int? ExpiryDaysOverride { get; init; }

    /// <summary>
    /// The lines that can get new links. When null, all lines of the invoice.
    /// </summary>
    public IReadOnlyCollection<Guid>? LineItemIds { get; init; }
}
