using System.Text.Json;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// Domain handler for one closed-allow-list <see cref="McpActionKind"/>.
/// Delegates strictly to tested core domain services; never bypasses business logic.
/// </summary>
public interface IMcpProposalHandler
{
    McpActionKind ActionKind { get; }

    McpProposalMode Mode { get; }

    IReadOnlyList<string> RequiredPermissions { get; }

    bool RequiresTypedConfirm { get; }

    /// <summary>
    /// Returns <see langword="true"/> when staging or executing this proposal requires an Umbraco Administrator.
    /// </summary>
    bool RequiresAdministrator => false;

    /// <summary>
    /// Returns <see langword="true"/> when staging or executing this proposal with the supplied payload
    /// mutates global cross-store resources (or shared Global <c>StoreId == null</c> provider rows) and
    /// therefore requires global-resource authorization (Administrator, single-store install, or access
    /// to all active stores).
    /// </summary>
    bool RequiresGlobalResourceAuthorization(JsonElement payload, IStoreContext? storeContext) => false;

    string? BuildConfirmationPhrase(McpProposalPreview preview);

    Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default);

    Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default);

    Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default);
}
