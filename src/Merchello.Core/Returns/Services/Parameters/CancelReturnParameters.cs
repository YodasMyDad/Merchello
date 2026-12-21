namespace Merchello.Core.Returns.Services.Parameters;

public class CancelReturnParameters
{
    public required Guid ReturnId { get; init; }
    public required string Reason { get; init; }
    public string? CancelledBy { get; init; }
    public bool IsCustomerSelfService { get; init; }
}
