using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Mcp.Proposals;

public sealed class McpProposalExecuteContext
{
    public required Guid UserKey { get; init; }

    public required string UserName { get; init; }

    public required string BaseUrl { get; init; }

    public required IUser CurrentUser { get; init; }

    /// <summary>
    /// The current values the proposal was checked against just before it is applied. A handler gives them to the
    /// service, which checks them again while it holds the write lock.
    /// </summary>
    internal McpProposalState? CheckedState { get; init; }

    internal McpProposalProgress Progress { get; } = new();
}
