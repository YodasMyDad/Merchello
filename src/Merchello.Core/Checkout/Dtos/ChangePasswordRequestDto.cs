namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Request to change the password for the currently signed-in member.
/// </summary>
public class ChangePasswordRequestDto
{
    /// <summary>
    /// The member's current password.
    /// </summary>
    public string CurrentPassword { get; set; } = string.Empty;

    /// <summary>
    /// The new password to set.
    /// </summary>
    public string NewPassword { get; set; } = string.Empty;

    /// <summary>
    /// Optional confirmation of the new password.
    /// </summary>
    public string? ConfirmPassword { get; set; }
}
