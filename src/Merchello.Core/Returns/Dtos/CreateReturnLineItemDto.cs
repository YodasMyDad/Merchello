namespace Merchello.Core.Returns.Dtos;

public class CreateReturnLineItemDto
{
    public Guid OriginalLineItemId { get; set; }
    public int QuantityRequested { get; set; }
    public Guid ReturnReasonId { get; set; }
    public string? CustomerComments { get; set; }
}
