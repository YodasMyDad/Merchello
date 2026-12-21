namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Request DTO for replacing tags on a single order/invoice.
/// </summary>
public class UpdateOrderTagsDto
{
    public List<string> Tags { get; set; } = [];
}
