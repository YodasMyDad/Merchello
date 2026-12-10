using Merchello.Core.Mcp.Models;

namespace Merchello.Core.Mcp.Services.Parameters;

public class McpProposalQueryParameters
{
    public McpProposalStatus? Status { get; set; }

    public McpActionKind? ActionKind { get; set; }

    public IReadOnlyCollection<McpActionKind>? AllowedActionKinds { get; init; }

    public AuthenticatedMcpContext? AuthorizedContext { get; init; }

    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = 25;
}
