namespace Merchello.Core.Returns.Dtos;

public class ReceiveReturnDto
{
    public List<ReceiveReturnLineItemDto> LineItems { get; set; } = [];
    public string? StaffNotes { get; set; }
    public bool AutoRestock { get; set; }
}
