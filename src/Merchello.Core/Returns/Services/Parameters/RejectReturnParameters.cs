namespace Merchello.Core.Returns.Services.Parameters;

public class RejectReturnParameters
{
    public required Guid ReturnId { get; init; }
    public required string RejectionReason { get; init; }
    public string? StaffNotes { get; init; }
    public string? RejectedBy { get; init; }
}
