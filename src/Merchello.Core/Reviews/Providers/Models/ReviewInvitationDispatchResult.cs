namespace Merchello.Core.Reviews.Providers.Models;

/// <summary>
/// Result of dispatching a review invitation through an <see cref="Interfaces.IReviewProvider"/>.
/// </summary>
public sealed record ReviewInvitationDispatchResult
{
    public bool Success { get; init; }

    public string? ExternalReferenceId { get; init; }

    public string? ErrorMessage { get; init; }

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
