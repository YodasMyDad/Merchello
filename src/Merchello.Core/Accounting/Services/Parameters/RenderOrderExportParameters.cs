using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Services.Parameters;

public class RenderOrderExportParameters
{
    public required IReadOnlyList<Guid> InvoiceIds { get; init; }
    public Guid? TemplateId { get; init; }
    public string? TemplateAlias { get; init; }
    public DocumentOutputFormat? FormatOverride { get; init; }
}
