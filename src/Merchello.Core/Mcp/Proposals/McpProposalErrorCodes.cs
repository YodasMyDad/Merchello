namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// Error codes of a proposal that failed while it was applied.
/// </summary>
internal static class McpProposalErrorCodes
{
    public const string ExecutionFailed = "execution_failed";
    public const string ExecutionPartlySaved = "execution_partly_saved";
    public const string ExecutionCancelled = "execution_cancelled";
    public const string ExecutionException = "execution_exception";
    public const string ExecutionAbandoned = "execution_abandoned";
    public const string HandoffFailed = "handoff_failed";
    public const string HandoffPartlySaved = "handoff_partly_saved";
    public const string HandoffCancelled = "handoff_cancelled";
    public const string HandoffException = "handoff_exception";

    /// <summary>
    /// A proposal with one of these codes may have left some of its changes behind.
    /// </summary>
    public static readonly IReadOnlyList<string> MayBePartlySaved =
    [
        ExecutionPartlySaved,
        ExecutionCancelled,
        ExecutionException,
        ExecutionAbandoned,
        HandoffPartlySaved,
        HandoffCancelled,
        HandoffException
    ];
}
