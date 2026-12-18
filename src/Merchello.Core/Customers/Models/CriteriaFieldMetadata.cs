namespace Merchello.Core.Customers.Models;

/// <summary>
/// Metadata about an available criteria field.
/// </summary>
public class CriteriaFieldMetadata
{
    /// <summary>
    /// The field identifier.
    /// </summary>
    public SegmentCriteriaField Field { get; set; }

    /// <summary>
    /// Display label for the field.
    /// </summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>
    /// Description of what the field represents.
    /// </summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// The data type of the field value.
    /// </summary>
    public CriteriaValueType ValueType { get; set; }

    /// <summary>
    /// Operators supported by this field.
    /// </summary>
    public List<SegmentCriteriaOperator> SupportedOperators { get; set; } = [];

    /// <summary>
    /// Optional UI input hint ("country", "tag", "boolean", "product", "collection", "culture", "currency", "channel", "sku").
    /// </summary>
    public string? InputHint { get; set; }

    /// <summary>
    /// Optional logical grouping category ("Orders", "Customer", "Purchases", "Engagement").
    /// </summary>
    public string? Category { get; set; }

    /// <summary>
    /// True for legacy fields preserved for backward compatibility (e.g., free-text Country superseded by CountryCode).
    /// </summary>
    public bool IsDeprecated { get; set; }
}
