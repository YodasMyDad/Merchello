namespace Merchello.Core.Mcp.Proposals;

public sealed class McpProposalPreview
{
    public List<McpProposalChangeItem> Changes { get; init; } = [];

    public List<string> Warnings { get; init; } = [];

    public List<string> Skipped { get; init; } = [];

    public int AffectedCount { get; init; }

    public Dictionary<string, object?>? Metadata { get; init; }
}
