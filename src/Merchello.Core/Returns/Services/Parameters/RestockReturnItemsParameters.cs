namespace Merchello.Core.Returns.Services.Parameters;

public class RestockReturnItemsParameters
{
    public required Guid ReturnId { get; init; }
    public List<RestockReturnLineItemParameters>? LineItems { get; init; }
    public string? PerformedBy { get; init; }
}
