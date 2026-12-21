namespace Merchello.Core.Returns.Services.Parameters;

public class RestockReturnLineItemParameters
{
    public required Guid ReturnLineItemId { get; init; }
    public required int QuantityToRestock { get; init; }
    public Guid? WarehouseId { get; init; }
}
