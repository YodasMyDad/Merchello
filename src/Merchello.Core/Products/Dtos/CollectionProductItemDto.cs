using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Product summary row displayed inside the Backoffice Collection Workspace and smart-rule preview.
/// </summary>
public class CollectionProductItemDto
{
    public Guid ProductRootId { get; set; }

    public string RootName { get; set; } = string.Empty;

    public string? RootUrl { get; set; }

    public string? Sku { get; set; }

    public string? ImageUrl { get; set; }

    public decimal MinPrice { get; set; }

    public decimal MaxPrice { get; set; }

    public string FormattedPriceRange { get; set; } = string.Empty;

    public ProductStatus Status { get; set; } = ProductStatus.Active;

    public string StatusLabel { get; set; } = string.Empty;

    public string StatusCssClass { get; set; } = string.Empty;

    public string? Vendor { get; set; }

    public string? ProductTypeName { get; set; }

    public int VariantCount { get; set; }

    public bool InStock { get; set; }

    public bool OnSale { get; set; }

    public int SortOrder { get; set; }

    public bool IsAutomatic { get; set; }
}
