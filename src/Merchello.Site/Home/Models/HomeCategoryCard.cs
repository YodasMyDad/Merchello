namespace Merchello.Site.Home.Models;

public class HomeCategoryCard
{
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int ProductCount { get; set; }
    public string? ImageUrl { get; set; }
    public string? AccentKey { get; set; }
}
