namespace Merchello.Core.Search.Models;

/// <summary>
/// Canonical sort option constants and normalization helpers shared across all
/// <see cref="Providers.Interfaces.ISearchProvider"/> implementations and catalog search APIs.
/// </summary>
public static class SearchSortOptions
{
    public const string Relevance = "relevance";
    public const string PriceAsc = "price-asc";
    public const string PriceDesc = "price-desc";
    public const string NameAsc = "name-asc";
    public const string NameDesc = "name-desc";
    public const string BestSelling = "bestselling";
    public const string Newest = "newest";
    public const string Oldest = "oldest";
    public const string Featured = "featured";
    public const string Rating = "rating";

    /// <summary>
    /// Normalizes user-supplied sort values and aliases into a canonical sort key.
    /// </summary>
    public static string Normalize(string? sortBy, string defaultSort = Relevance)
    {
        if (string.IsNullOrWhiteSpace(sortBy))
        {
            return defaultSort;
        }

        return sortBy.Trim().ToLowerInvariant() switch
        {
            "relevance" or "default" => Relevance,
            "price-asc" or "price_asc" => PriceAsc,
            "price-desc" or "price_desc" => PriceDesc,
            "name-asc" or "name_asc" or "title-asc" or "title_asc" => NameAsc,
            "name-desc" or "name_desc" or "title-desc" or "title_desc" => NameDesc,
            "bestselling" or "best-selling" or "best_selling" or "popularity" => BestSelling,
            "newest" or "date-desc" or "date_desc" or "newest-first" => Newest,
            "oldest" or "date-asc" or "date_asc" => Oldest,
            "featured" or "featured-asc" or "manual" => Featured,
            "rating" or "rating-desc" or "rating_desc" or "highest-rated" or "top-rated" => Rating,
            _ => defaultSort
        };
    }
}
