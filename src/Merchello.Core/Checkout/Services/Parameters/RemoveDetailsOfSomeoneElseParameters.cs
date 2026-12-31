namespace Merchello.Core.Checkout.Services.Parameters;

/// <summary>
/// Parameters for taking out of a guest's basket what somebody else typed, when a customer signs in with that browser.
/// </summary>
public class RemoveDetailsOfSomeoneElseParameters
{
    /// <summary>
    /// The basket of the guest.
    /// </summary>
    public required Guid BasketId { get; init; }

    /// <summary>
    /// The email address of the customer who signs in.
    /// </summary>
    public required string Email { get; init; }
}
