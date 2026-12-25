namespace Merchello.Core.Reviews.Services;

internal enum ReviewInvitationSendDecision
{
    Send,

    /// <summary>
    /// The order may still go on, so ask again later.
    /// </summary>
    Postpone,

    Stop
}
