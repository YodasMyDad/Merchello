using Merchello.Core.Mcp.Models;

namespace Merchello.Core.Mcp.Proposals;

public sealed class McpStagedProposalData
{
    public required McpActionKind ActionKind { get; init; }

    public McpProposalMode Mode { get; init; } = McpProposalMode.DirectExecute;

    public required string Title { get; init; }

    public required string Summary { get; init; }

    public required string PayloadJson { get; init; }

    public required McpProposalPreview Preview { get; init; }

    public IReadOnlyList<string> TargetIds { get; init; } = [];

    public required string SnapshotHash { get; init; }

    public string? ConfirmationPhrase { get; init; }

    public bool RequiresTypedConfirm { get; init; }

    public IReadOnlyList<string> RequiredPermissions { get; init; } = [];

    /// <summary>
    /// Backoffice route template; supports <c>{proposalId}</c> placeholder replaced after persistence.
    /// </summary>
    public string ReviewPath { get; init; } = "/umbraco/section/merchello/workspace/merchello-root/edit/root?tab=mcp&mcpProposal={proposalId}";
}
