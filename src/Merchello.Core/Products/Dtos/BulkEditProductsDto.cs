using System.ComponentModel.DataAnnotations;
using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Request payload for applying bulk edits across multiple product roots.
/// Only non-null operations are applied.
/// </summary>
public class BulkEditProductsDto
{
    public List<Guid> ProductRootIds { get; set; } = [];

    public ProductStatus? Status { get; set; }

    public Guid? TaxGroupId { get; set; }

    [MaxLength(200)]
    public string? Vendor { get; set; }

    public bool ClearVendor { get; set; }

    public BulkPriceAdjustmentDto? PriceAdjustment { get; set; }

    public BulkCompareAtPriceAdjustmentDto? CompareAtPriceAdjustment { get; set; }

    public List<string>? AddTags { get; set; }

    public List<string>? RemoveTags { get; set; }

    public List<Guid>? AddCollectionIds { get; set; }

    public List<Guid>? RemoveCollectionIds { get; set; }

    public List<Guid>? AddWarehouseIds { get; set; }

    public List<Guid>? RemoveWarehouseIds { get; set; }
}
