using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Parameters;

namespace Merchello.Core.Accounting.Services.Interfaces;

/// <summary>
/// Renders single or batch order exports (CSV, XML, JSON, or custom Razor export templates).
/// </summary>
public interface IOrderExportRenderer
{
    Task<RenderedDocumentResult?> RenderExportAsync(RenderOrderExportParameters parameters, CancellationToken ct = default);
}
