namespace Merchello.Core.Returns.Services.Parameters;

public class MarkReturnInTransitParameters
{
    public required Guid ReturnId { get; init; }
    public string? Carrier { get; init; }
    public string? TrackingNumber { get; init; }
    public string? StaffNotes { get; init; }
    public bool IsCustomerSelfService { get; init; }
}
