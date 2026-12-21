namespace Merchello.Core.Customers.Models;

/// <summary>
/// Result of processing a signed marketing double-opt-in confirmation token.
/// </summary>
public class MarketingConsentConfirmationResult
{
    public bool Success { get; set; }
    public bool AlreadyConfirmed { get; set; }
    public MarketingConsentConfirmationStatus Status { get; set; } = MarketingConsentConfirmationStatus.Invalid;
    public Guid? CustomerId { get; set; }
    public string? Email { get; set; }
    public string? MaskedEmail { get; set; }
    public string Message { get; set; } = string.Empty;
}
