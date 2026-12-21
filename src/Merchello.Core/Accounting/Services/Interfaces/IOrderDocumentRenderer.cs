using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Parameters;

namespace Merchello.Core.Accounting.Services.Interfaces;

/// <summary>
/// Renders printable order documents (PDF invoices, packing slips, warehouse pick lists, and custom print templates).
/// </summary>
public interface IOrderDocumentRenderer
{
    Task<RenderedDocumentResult?> RenderInvoicePdfAsync(Guid invoiceId, string? templateAlias = null, CancellationToken ct = default);

    Task<RenderedDocumentResult?> RenderPackingSlipPdfAsync(Guid orderId, bool hidePrices = true, string? templateAlias = null, CancellationToken ct = default);

    Task<RenderedDocumentResult?> RenderBatchPrintAsync(RenderOrderDocumentParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Renders a sample document preview for an unsaved or saved print template using realistic sample order data.
    /// </summary>
    Task<RenderedDocumentResult?> RenderSamplePreviewAsync(
        DocumentTemplate template,
        bool hidePrices = false,
        CancellationToken ct = default) =>
        Task.FromResult<RenderedDocumentResult?>(null);
}
