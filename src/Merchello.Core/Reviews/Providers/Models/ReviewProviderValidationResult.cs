namespace Merchello.Core.Reviews.Providers.Models;

/// <summary>
/// Result of validating / testing a review provider's configuration and connectivity.
/// </summary>
public sealed record ReviewProviderValidationResult
{
    public bool IsValid { get; init; }

    public string? ErrorMessage { get; init; }

    public Dictionary<string, string> Details { get; init; } = [];

    public static ReviewProviderValidationResult Valid(Dictionary<string, string>? details = null) =>
        new()
        {
            IsValid = true,
            Details = details ?? []
        };

    public static ReviewProviderValidationResult Invalid(string errorMessage, Dictionary<string, string>? details = null) =>
        new()
        {
            IsValid = false,
            ErrorMessage = errorMessage,
            Details = details ?? []
        };
}
