namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Result of a sign-in attempt during checkout.
/// </summary>
public class SignInResultDto
{
    /// <summary>
    /// Whether the sign-in was successful.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// Number of failed login attempts in the current session.
    /// </summary>
    public int FailedAttempts { get; set; }

    /// <summary>
    /// Whether to show the forgot password link (after multiple failures).
    /// </summary>
    public bool ShowForgotPassword { get; set; }

    /// <summary>
    /// Error message if sign-in failed.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// The member key of the signed-in member, used to link the customer record.
    /// </summary>
    public Guid? MemberKey { get; set; }

    /// <summary>
    /// Whether the basket had details of somebody else, such as an address or a note, which were removed. The page must no
    /// longer show or save them.
    /// </summary>
    public bool AreDetailsRemoved { get; set; }
}
