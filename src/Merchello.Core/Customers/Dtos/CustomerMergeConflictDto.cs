namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Describes a profile difference or conflict detected when previewing a customer merge.
/// </summary>
public class CustomerMergeConflictDto
{
    public string Field { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string? SourceValue { get; set; }

    public string? TargetValue { get; set; }

    public bool RequiresExplicitResolution { get; set; }
}
