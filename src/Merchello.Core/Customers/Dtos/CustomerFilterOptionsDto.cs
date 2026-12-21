namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Filter dropdown options for the Backoffice Customers list.
/// </summary>
public class CustomerFilterOptionsDto
{
    public List<string> Tags { get; set; } = [];
    public List<SegmentLookupOptionDto> Countries { get; set; } = [];
    public List<CustomerSegmentBadgeDto> Segments { get; set; } = [];
}
