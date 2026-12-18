namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Request payload for bulk adding/removing tags across multiple customers.
/// </summary>
public class BulkCustomerTagsDto
{
    public List<Guid> CustomerIds { get; set; } = [];
    public List<string>? AddTags { get; set; }
    public List<string>? RemoveTags { get; set; }
}
