namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Lookup options powering dropdowns and autocomplete in the Segment Criteria Builder.
/// </summary>
public class SegmentCriteriaOptionsDto
{
    public List<SegmentLookupOptionDto> Countries { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public List<SegmentLookupOptionDto> Collections { get; set; } = [];
    public List<SegmentLookupOptionDto> Cultures { get; set; } = [];
    public List<string> Currencies { get; set; } = [];
    public List<string> Channels { get; set; } = [];
}
