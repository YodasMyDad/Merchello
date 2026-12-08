namespace Merchello.Core.Mcp.Models;

/// <summary>
/// Lifecycle status of an <see cref="McpActionProposal"/>.
/// </summary>
public enum McpProposalStatus
{
    Pending = 0,
    Executing = 1,
    Executed = 2,
    Cancelled = 3,
    Expired = 4,
    Failed = 5
}
