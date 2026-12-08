using Merchello.Core.Mcp.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// Completes a <see cref="McpProposalMode.ProviderSecretHandoff"/> proposal inside Backoffice
/// by merging human-entered secret fields in memory directly into the provider manager
/// (encrypted by <c>IProviderSettingsProtector</c>) without ever storing secrets in proposals or audit logs.
/// </summary>
public interface IMcpProviderHandoffCompleter
{
    Task<CrudResult<object>> CompleteHandoffAsync(
        McpActionProposal proposal,
        IReadOnlyDictionary<string, string> secretFields,
        bool? enableAfterSave,
        bool? isTestModeOverride,
        McpProposalExecuteContext context,
        CancellationToken ct = default);
}
