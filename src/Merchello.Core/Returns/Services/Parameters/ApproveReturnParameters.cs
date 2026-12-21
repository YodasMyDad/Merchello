using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Services.Parameters;

public class ApproveReturnParameters
{
    public required Guid ReturnId { get; init; }
    public string? ApprovedBy { get; init; }
    public string? Carrier { get; init; }
    public string? TrackingNumber { get; init; }
    public string? StaffNotes { get; init; }
    public ReturnType? ReturnType { get; init; }
}
