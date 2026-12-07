namespace Merchello.Core.ProductFeeds.Dtos;

public class ProductFeedFilterConfigDto
{
    public List<Guid> ProductTypeIds { get; set; } = [];
    public List<Guid> CollectionIds { get; set; } = [];
    public List<ProductFeedFilterValueGroupDto> FilterValueGroups { get; set; } = [];
    public List<Guid> WarehouseIds { get; set; } = [];
    public bool ExcludeOutOfStock { get; set; }
    public bool ExcludeDigitalProducts { get; set; }
    public bool ExcludeHiddenFromSearch { get; set; }
    public bool OnlyOnSale { get; set; }
    public decimal? MinPrice { get; set; }
    public decimal? MaxPrice { get; set; }
}