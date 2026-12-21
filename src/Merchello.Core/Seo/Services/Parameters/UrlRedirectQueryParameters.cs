namespace Merchello.Core.Seo.Services.Parameters;

public class UrlRedirectQueryParameters
{
    public string? Search { get; init; }
    public Guid? ProductRootId { get; init; }
    public string? Culture { get; init; }
    public int? StatusCode { get; init; }
    public bool? IsFromHistory { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}
