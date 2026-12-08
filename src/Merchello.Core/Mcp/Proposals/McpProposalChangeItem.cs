namespace Merchello.Core.Mcp.Proposals;

public sealed class McpProposalChangeItem
{
    public required string Entity { get; init; }

    public required string Field { get; init; }

    public string? OldValue { get; init; }

    public string? NewValue { get; init; }

    public string Operation { get; init; } = "update";
}
