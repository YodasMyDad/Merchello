namespace Merchello.Core.Subscriptions.Providers.Models;

/// <summary>
/// Result of creating a hosted customer billing portal session (e.g. Stripe Billing Portal).
/// </summary>
public class ProviderPortalSessionResult
{
    public bool Success { get; init; }
    public string? Url { get; init; }
    public string? ErrorMessage { get; init; }

    public static ProviderPortalSessionResult Succeeded(string url) => new() { Success = true, Url = url };
    public static ProviderPortalSessionResult Failed(string errorMessage) => new() { Success = false, ErrorMessage = errorMessage };
}
