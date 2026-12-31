using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Storefront.Models;

namespace Merchello.Site.Category.Models;

public class CategoryPageViewModel
{
    public PaginatedList<Product> Products { get; set; } = new();
    public List<ProductFilterGroup> FilterGroups { get; set; } = [];
    public List<Guid> SelectedFilterKeys { get; set; } = [];
    public List<ActiveFilterItem> ActiveFilters { get; set; } = [];
    public Guid CollectionId { get; set; }
    public string? CollectionName { get; set; }
    public string? Search { get; set; }
    public bool HasCollection { get; set; }
    public bool HasProductsInCollection { get; set; }
    public bool HasActiveFilters { get; set; }
    public decimal? MinPrice { get; set; }
    public decimal? MaxPrice { get; set; }
    public decimal PriceRangeMin { get; set; }
    public decimal PriceRangeMax { get; set; }
    public decimal SliderMin { get; set; }
    public decimal SliderMax { get; set; }
    public decimal PriceFilterTaxRate { get; set; }
    public decimal? PriceFilterHomeTaxRate { get; set; }
    public bool PriceFilterHasMixedTax { get; set; }
    public ProductOrderBy OrderBy { get; set; } = ProductOrderBy.PriceAsc;
    public int CurrentPage { get; set; } = 1;
    public int PageSize { get; set; } = 12;
    public StorefrontDisplayContext? DisplayContext { get; set; }
    public Dictionary<Guid, string?> ProductImages { get; set; } = [];

    public bool HasPriceSlider => HasProductsInCollection && SliderMax > SliderMin;
    public bool HasSidebarFilters => HasPriceSlider || FilterGroups.Count > 0;
}
