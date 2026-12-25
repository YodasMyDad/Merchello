namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// A record that an identifier in a proposal points at, as far as the active store may use it.
/// </summary>
internal sealed record McpProposalRecord(McpProposalRecordKind Kind, string? Name);
