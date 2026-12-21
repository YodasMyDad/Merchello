using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Dtos;

public class ApproveReturnDto
{
    public string? Carrier { get; set; }
    public string? TrackingNumber { get; set; }
    public string? StaffNotes { get; set; }
    public ReturnType? ReturnType { get; set; }
}
