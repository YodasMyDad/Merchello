using Merchello.Core.Seo.Models;

namespace Merchello.Core.Seo.Services.Parameters;

public class ExportUrlRedirectsCsvParameters
{
    public string? Search { get; init; }
    public Guid? ProductRootId { get; init; }
    public string? Culture { get; init; }
    public int? StatusCode { get; init; }
    public bool? IsFromHistory { get; init; }
    public ProductUrlChangeResolution? HistoryResolution { get; init; }
}
