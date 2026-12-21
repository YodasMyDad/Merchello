namespace Merchello.Core.Returns.Services.Parameters;

public class CreateReturnLineItemParameters
{
    public required Guid OriginalLineItemId { get; init; }
    public required int QuantityRequested { get; init; }
    public required Guid ReturnReasonId { get; init; }
    public string? CustomerComments { get; init; }
}
