using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Services.Parameters;

public class ReceiveReturnLineItemParameters
{
    public required Guid ReturnLineItemId { get; init; }
    public required int QuantityReceived { get; init; }
    public ReturnLineItemCondition Condition { get; init; } = ReturnLineItemCondition.New;
    public bool ShouldRestock { get; init; } = true;
}
