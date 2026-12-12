namespace Merchello.Core.Mcp.Models;

public sealed class McpMaintenanceResult
{
    public int ExpiredProposalsCount { get; init; }

    public int DeletedAuthorizeRequestsCount { get; init; }

    public int DeletedAuthCodesCount { get; init; }

    public int ScrubbedProposalPayloadsCount { get; init; }

    public int PurgedGrantsCount { get; init; }

    public int AbandonedExecutingProposalsCount { get; init; }

    public int PurgedClientsCount { get; init; }
}
