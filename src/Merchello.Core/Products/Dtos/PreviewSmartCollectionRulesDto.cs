using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Request payload for live previewing smart collection rules before saving.
/// </summary>
public class PreviewSmartCollectionRulesDto
{
    public CollectionRuleMatchMode RuleMatchMode { get; set; } = CollectionRuleMatchMode.All;

    public List<CollectionRuleDto> Rules { get; set; } = [];

    public int MaxSampleItems { get; set; } = 20;
}
