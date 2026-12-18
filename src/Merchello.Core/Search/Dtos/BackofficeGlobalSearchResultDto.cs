namespace Merchello.Core.Search.Dtos;

/// <summary>
/// Paginated response from Merchello's backoffice global search endpoint.
/// </summary>
public class BackofficeGlobalSearchResultDto
{
    public int Total { get; set; }

    public List<BackofficeGlobalSearchItemDto> Items { get; set; } = [];
}
