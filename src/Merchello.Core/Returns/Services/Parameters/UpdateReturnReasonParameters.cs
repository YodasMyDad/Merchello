namespace Merchello.Core.Returns.Services.Parameters;

public class UpdateReturnReasonParameters
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public bool RequiresCustomerComment { get; init; }
    public bool IsActive { get; init; } = true;
    public int SortOrder { get; init; }
}
