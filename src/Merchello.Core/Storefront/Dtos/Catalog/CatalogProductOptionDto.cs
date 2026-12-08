using Merchello.Core.Products.Models;

namespace Merchello.Core.Storefront.Dtos.Catalog;

/// <summary>
/// Option DTO exposed on the Headless Storefront Catalog API including custom input metadata (P5.3 / P5.4).
/// </summary>
public class CatalogProductOptionDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Alias { get; set; }
    public int SortOrder { get; set; }
    public string? OptionTypeAlias { get; set; }
    public string? OptionUiAlias { get; set; }
    public bool IsVariant { get; set; }
    public bool IsMultiSelect { get; set; }
    public bool IsRequired { get; set; }
    public OptionInputType InputType { get; set; } = OptionInputType.Select;
    public int? MaxLength { get; set; }
    public string? ValidationRegex { get; set; }
    public List<string>? AllowedFileExtensions { get; set; }
    public long? MaxFileSizeBytes { get; set; }
    public List<CatalogProductOptionValueDto> Values { get; set; } = [];
}
