namespace Merchello.Core.Search.Dtos;

/// <summary>
/// Configurable field descriptor for a pluggable search provider (P5.4).
/// </summary>
public class SearchProviderConfigFieldDto
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string FieldType { get; set; } = "text";
    public bool IsRequired { get; set; }
    public bool IsSensitive { get; set; }
    public string? DefaultValue { get; set; }
}
