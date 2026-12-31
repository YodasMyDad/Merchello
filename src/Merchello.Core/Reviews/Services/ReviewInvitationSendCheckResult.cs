namespace Merchello.Core.Reviews.Services;

/// <summary>
/// What to do with a due review e-mail, and why it does not go out now.
/// </summary>
internal sealed record ReviewInvitationSendCheckResult(ReviewInvitationSendDecision Decision, string? Reason = null);
