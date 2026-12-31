namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Request to sign in with an existing member account during checkout.
/// </summary>
public class SignInRequestDto
{
    /// <summary>
    /// The member's email address.
    /// </summary>
    public required string Email { get; set; }

    /// <summary>
    /// The member's password.
    /// </summary>
    public required string Password { get; set; }

    /// <summary>
    /// Whether the shopper typed or changed the address on the page that signs in. It is theirs then, whatever email address
    /// they gave before. Otherwise the server removes details that came with the email address of somebody else.
    /// </summary>
    public bool AreDetailsTypedHere { get; set; }
}
