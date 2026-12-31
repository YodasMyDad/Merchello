namespace Merchello.Core.Reviews.Providers.Models;

/// <summary>
/// Result of dispatching a review invitation through an <see cref="Interfaces.IReviewProvider"/>.
/// </summary>
public sealed record ReviewInvitationDispatchResult
{
    public bool Success { get; init; }

    public string? ExternalReferenceId { get; init; }

    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Set to <c>false</c> when trying again cannot help, for example because no e-mail is set up. Only read on a failure.
    /// </summary>
    public bool ShouldRetry { get; init; } = true;

    public static ReviewInvitationDispatchResult Ok(string? externalReferenceId = null) =>
        new()
        {
            Success = true,
            ExternalReferenceId = externalReferenceId
        };

    public static ReviewInvitationDispatchResult Failed(string errorMessage) =>
        new()
        {
            Success = false,
            ErrorMessage = errorMessage
        };
}
