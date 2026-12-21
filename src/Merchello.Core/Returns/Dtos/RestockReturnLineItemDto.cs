namespace Merchello.Core.Returns.Dtos;

public class RestockReturnLineItemDto
{
    public Guid ReturnLineItemId { get; set; }
    public int QuantityToRestock { get; set; }
    public Guid? WarehouseId { get; set; }
}
