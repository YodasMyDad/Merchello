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

    /// <summary>
    /// Reads the values the payload is about to change, in the same shape as the payload. The proposal service
    /// compares the two to build the change list a person reviews, and does so again before it applies them.
    /// <para>
    /// Rules for the payload: a property that is left out stays as it is and must not be written; an explicit
    /// null clears the value; <see cref="ExecuteAsync"/> writes nothing that is not in the payload or in
    /// <see cref="McpProposalState.Effects"/>.
    /// </para>
    /// <para>A handler that returns <see langword="null"/> (the default) cannot stage or apply proposals.</para>
    /// </summary>
    Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default) =>
        Task.FromResult<McpProposalState?>(null);

    Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default);

    Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default);
}
