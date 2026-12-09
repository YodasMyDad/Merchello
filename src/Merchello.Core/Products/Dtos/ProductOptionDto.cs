namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Product option for the product detail view
/// </summary>
public class ProductOptionDto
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
    public Merchello.Core.Products.Models.OptionInputType InputType { get; set; } = Merchello.Core.Products.Models.OptionInputType.Select;
    public int? MaxLength { get; set; }
    public string? ValidationRegex { get; set; }
    public List<string>? AllowedFileExtensions { get; set; }
    public long? MaxFileSizeBytes { get; set; }
    public List<ProductOptionValueDto> Values { get; set; } = [];
}
