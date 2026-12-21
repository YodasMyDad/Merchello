namespace Merchello.Core.Accounting.Services.Parameters;

public class RenderOrderDocumentParameters
{
    public required IReadOnlyList<Guid> InvoiceIds { get; init; }
    public Guid? TemplateId { get; init; }
    public string? TemplateAlias { get; init; }
    public bool HidePrices { get; init; }

    /// <summary>
    /// Forces PDF output (<c>application/pdf</c>) even if the resolved template is configured with
    /// <see cref="Models.DocumentOutputFormat.Html"/>, converting HTML layouts via the PDF renderer.
    /// </summary>
    public bool ForcePdf { get; init; }
}
