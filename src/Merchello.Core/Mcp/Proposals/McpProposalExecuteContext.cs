using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Mcp.Proposals;

public sealed class McpProposalExecuteContext
{
    public required Guid UserKey { get; init; }

    public required string UserName { get; init; }

    public required string BaseUrl { get; init; }

    public required IUser CurrentUser { get; init; }
}
