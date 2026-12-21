namespace Merchello.Core.Products.Models;

/// <summary>
/// Validation outcome for a set of automated collection rules.
/// </summary>
public class CollectionRuleValidationResult
{
    public bool IsValid => Errors.Count == 0;

    public List<string> Errors { get; init; } = [];
}
