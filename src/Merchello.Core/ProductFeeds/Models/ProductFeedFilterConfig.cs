namespace Merchello.Core.ProductFeeds.Models;

public class ProductFeedFilterConfig
{
    public List<Guid> ProductTypeIds { get; set; } = [];
    public List<Guid> CollectionIds { get; set; } = [];
    public List<ProductFeedFilterValueGroup> FilterValueGroups { get; set; } = [];
    public List<Guid> WarehouseIds { get; set; } = [];
    public bool ExcludeOutOfStock { get; set; }
    public bool ExcludeDigitalProducts { get; set; }
    public bool ExcludeHiddenFromSearch { get; set; }
    public bool OnlyOnSale { get; set; }
    public decimal? MinPrice { get; set; }
    public decimal? MaxPrice { get; set; }
}