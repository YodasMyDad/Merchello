using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Parameters;

namespace Merchello.Core.Accounting.Services.Interfaces;

/// <summary>
/// Renders single or batch order exports (CSV, XML, JSON, or custom Razor export templates).
/// </summary>
public interface IOrderExportRenderer
{
    Task<RenderedDocumentResult?> RenderExportAsync(RenderOrderExportParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Renders a sample export preview (e.g., CSV with custom column selection) using synthetic sample order data.
    /// </summary>
    Task<RenderedDocumentResult?> RenderSamplePreviewAsync(DocumentTemplate template, CancellationToken ct = default) =>
        Task.FromResult<RenderedDocumentResult?>(null);
}
