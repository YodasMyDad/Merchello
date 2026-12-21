namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Result of a member password change attempt.
/// </summary>
public class ChangePasswordResultDto
{
    /// <summary>
    /// Whether the password was changed successfully.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// Error message if the password change failed.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Password validation errors if the new password does not meet requirements.
    /// </summary>
    public List<string> ValidationErrors { get; set; } = [];
}
