namespace Merchello.Core.Checkout.Services.Parameters;

/// <summary>
/// Parameters for remembering which email address the details in a checkout came with.
/// </summary>
public class SaveDetailsEmailParameters
{
    /// <summary>
    /// The basket of the checkout.
    /// </summary>
    public required Guid BasketId { get; init; }

    /// <summary>
    /// The email address that the details came with, whatever the addresses say.
    /// </summary>
    public required string Email { get; init; }

    /// <summary>
    /// Whether this is the customer who signs in. A delivery address that was put aside for pickup, and came with another email
    /// address, is removed then.
    /// </summary>
    public bool IsSignIn { get; init; }
}
