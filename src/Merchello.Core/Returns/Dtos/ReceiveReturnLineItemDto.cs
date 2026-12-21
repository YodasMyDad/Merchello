using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Dtos;

public class ReceiveReturnLineItemDto
{
    public Guid ReturnLineItemId { get; set; }
    public int QuantityReceived { get; set; }
    public ReturnLineItemCondition Condition { get; set; } = ReturnLineItemCondition.New;
    public bool ShouldRestock { get; set; } = true;
}
