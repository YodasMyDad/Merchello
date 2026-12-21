using Merchello.Core.Seo.Models;

namespace Merchello.Core.Seo.Services.Parameters;

public class GetPendingUrlChangesParameters
{
    public ProductUrlChangeResolution? Resolution { get; init; } = ProductUrlChangeResolution.Pending;
    public Guid? ProductRootId { get; init; }
    public string? Search { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}
