namespace Merchello.Core.Returns.Services.Parameters;

public class ReceiveReturnParameters
{
    public required Guid ReturnId { get; init; }
    public required List<ReceiveReturnLineItemParameters> LineItems { get; init; }
    public string? StaffNotes { get; init; }
    public bool AutoRestock { get; init; }
    public string? ReceivedBy { get; init; }
}
