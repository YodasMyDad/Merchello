namespace Merchello.Site.Shared.Components.Pagination;

public class PaginationViewModel
{
    public int CurrentPage { get; set; }
    public int TotalPages { get; set; }
    public int TotalItems { get; set; }
    public bool HasPreviousPage => CurrentPage > 1;
    public bool HasNextPage => CurrentPage < TotalPages;
    public Func<int, string> BuildPageUrl { get; set; } = page => $"?page={page}";
}
