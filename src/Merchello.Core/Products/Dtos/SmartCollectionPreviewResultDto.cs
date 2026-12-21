namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Live preview result for smart collection rule evaluation.
/// </summary>
public class SmartCollectionPreviewResultDto
{
    public int MatchingCount { get; set; }

    public List<CollectionProductItemDto> SampleProducts { get; set; } = [];

    public List<string> ValidationErrors { get; set; } = [];
}
