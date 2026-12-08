namespace Merchello.Core.Mcp.Models;

/// <summary>
/// Execution workflow mode for an <see cref="McpActionProposal"/>.
/// </summary>
public enum McpProposalMode
{
    DirectExecute = 0,
    ProviderSecretHandoff = 1,
    DataSyncReview = 2
}
