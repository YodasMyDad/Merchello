using System.Text.Json;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// A real handler, with something that happens after the last check of the list and before the handler saves.
/// </summary>
internal sealed class InterruptedProposalHandler(IMcpProposalHandler inner, Func<Task> beforeSave) : IMcpProposalHandler
{
    public McpActionKind ActionKind => inner.ActionKind;

    public McpProposalMode Mode => inner.Mode;

    public IReadOnlyList<string> RequiredPermissions => inner.RequiredPermissions;

    public bool RequiresTypedConfirm => inner.RequiresTypedConfirm;

    public bool RequiresAdministrator => inner.RequiresAdministrator;

    public bool RequiresGlobalResourceAuthorization(JsonElement payload, IStoreContext? storeContext) =>
        inner.RequiresGlobalResourceAuthorization(payload, storeContext);

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => inner.BuildConfirmationPhrase(preview);

    public Task<CrudResult<McpStagedProposalData>> StageAsync(McpProposalStageContext context, JsonElement arguments, CancellationToken ct = default) =>
        inner.StageAsync(context, arguments, ct);

    public Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default) =>
        inner.ReadCurrentStateAsync(payload, ct);

    public Task<string> ComputeSnapshotHashAsync(JsonElement payload, IReadOnlyList<string> targetIds, CancellationToken ct = default) =>
        inner.ComputeSnapshotHashAsync(payload, targetIds, ct);

    public async Task<CrudResult<object>> ExecuteAsync(McpActionProposal proposal, McpProposalExecuteContext context, CancellationToken ct = default)
    {
        await beforeSave();
        return await inner.ExecuteAsync(proposal, context, ct);
    }
}
