namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Generic value/label option used by segment criteria dropdowns (collections, cultures, etc.).
/// </summary>
public class SegmentLookupOptionDto
{
    public string Value { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
}
