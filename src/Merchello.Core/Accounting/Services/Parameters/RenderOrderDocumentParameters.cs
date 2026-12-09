namespace Merchello.Core.Accounting.Services.Parameters;

public class RenderOrderDocumentParameters
{
    public required IReadOnlyList<Guid> InvoiceIds { get; init; }
    public Guid? TemplateId { get; init; }
    public string? TemplateAlias { get; init; }
    public bool HidePrices { get; init; }
}
