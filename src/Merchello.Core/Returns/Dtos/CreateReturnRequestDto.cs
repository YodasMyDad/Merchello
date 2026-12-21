using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Dtos;

public class CreateReturnRequestDto
{
    public Guid? OrderId { get; set; }
    public ReturnType ReturnType { get; set; } = ReturnType.Refund;
    public string? CustomerNotes { get; set; }
    public string? StaffNotes { get; set; }
    public bool AutoApprove { get; set; }
    public List<CreateReturnLineItemDto> LineItems { get; set; } = [];
}
