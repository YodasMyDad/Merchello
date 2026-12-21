namespace Merchello.Core.Customers.Services.Parameters;

/// <summary>
/// Parameters for bulk tag additions and removals on customers.
/// </summary>
public class BulkUpdateCustomerTagsParameters
{
    public List<Guid> CustomerIds { get; init; } = [];
    public List<string>? AddTags { get; init; }
    public List<string>? RemoveTags { get; init; }
}
