namespace Merchello.Core.Checkout.Services.Parameters;

/// <summary>
/// Parameters for changing the currently signed-in member's password.
/// </summary>
public class ChangePasswordParameters
{
    /// <summary>
    /// The authenticated member's key (GUID).
    /// </summary>
    public required Guid MemberKey { get; set; }

    /// <summary>
    /// The member's current password.
    /// </summary>
    public required string CurrentPassword { get; set; }

    /// <summary>
    /// The new password to set.
    /// </summary>
    public required string NewPassword { get; set; }
}
