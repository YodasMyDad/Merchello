namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Action required details returned to checkout payment adapters (e.g., 3DS challenge).
/// </summary>
public class PaymentActionRequiredDto
{
    /// <summary>
    /// Type of action required (e.g., "3ds_challenge", "redirect", "confirm").
    /// </summary>
    public required string Type { get; set; }

    /// <summary>
    /// URL to redirect the customer to (for redirect-based actions).
    /// </summary>
    public string? RedirectUrl { get; set; }

    /// <summary>
    /// URL for 3DS challenge iframe.
    /// </summary>
    public string? ChallengeUrl { get; set; }

    /// <summary>
    /// Provider-specific challenge payload fields.
    /// </summary>
    public Dictionary<string, string?>? ChallengeData { get; set; }

    /// <summary>
    /// Client secret or token needed for client-side confirmation.
    /// </summary>
    public string? ClientSecret { get; set; }
}
