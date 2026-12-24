namespace Merchello.Core.Returns.Services.Parameters;

public class CancelReturnParameters
{
    public required Guid ReturnId { get; init; }
    public required string Reason { get; init; }
    public string? CancelledBy { get; init; }
    public bool IsCustomerSelfService { get; init; }

    /// <summary>
    /// Staff checked the gateway: these refunds of the return, by number, were not made. A return with refunds that got no
    /// clear answer can only be cancelled when all of them are named.
    /// </summary>
    public IReadOnlyList<int> RefundsNotMade { get; init; } = [];
}
