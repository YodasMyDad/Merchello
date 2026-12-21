namespace Merchello.Core.Returns.Dtos;

public class RejectReturnDto
{
    public string RejectionReason { get; set; } = string.Empty;
    public string? StaffNotes { get; set; }
}
