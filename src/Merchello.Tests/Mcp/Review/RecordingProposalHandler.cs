using System.Text.Json;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Shared.Models;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// A handler that renames something, and runs <paramref name="work"/> when it is applied.
/// </summary>
/// <param name="kind">The kind of proposal.</param>
/// <param name="work">What happens when the proposal is applied.</param>
/// <param name="isNew">The record does not exist yet. Its name is the name in the arguments.</param>
internal sealed class RecordingProposalHandler(
    McpActionKind kind,
    Func<McpActionProposal, McpProposalExecuteContext, Task<CrudResult<object>?>> work,
    bool isNew = false)
    : IMcpProposalHandler, IMcpProviderHandoffCompleter
{
    public RecordingProposalHandler(McpActionKind kind, Func<McpActionProposal, Task> work)
        : this(kind, async (proposal, _) =>
        {
            await work(proposal);
            return null;
        })
    {
    }

    public McpActionKind ActionKind => kind;

    public McpProposalMode Mode => kind == McpActionKind.ProviderHandoff
        ? McpProposalMode.ProviderSecretHandoff
        : McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [];

    public bool RequiresTypedConfirm => false;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => null;

    public Task<CrudResult<McpStagedProposalData>> StageAsync(McpProposalStageContext context, JsonElement arguments, CancellationToken ct = default) =>
        Task.FromResult(new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = kind,
                Mode = Mode,
                Title = "Rename",
                Summary = "Rename",
                PayloadJson = arguments.GetRawText(),
                Preview = new McpProposalPreview { AffectedCount = 1 },
                TargetIds = [],
                SnapshotHash = "same",
                RequiredPermissions = []
            }
        });

    public Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default) =>
        Task.FromResult<McpProposalState?>(isNew
            ? McpProposalState.ForNew($"Record '{payload.GetProperty("name").GetString()}'")
            : McpProposalState.ForExisting("Record", new() { ["name"] = "Old" }));

    public Task<string> ComputeSnapshotHashAsync(JsonElement payload, IReadOnlyList<string> targetIds, CancellationToken ct = default) =>
        Task.FromResult("same");

    public Task<CrudResult<object>> ExecuteAsync(McpActionProposal proposal, McpProposalExecuteContext context, CancellationToken ct = default) =>
        WorkAsync(proposal, context);

    public Task<CrudResult<object>> CompleteHandoffAsync(
        McpActionProposal proposal,
        IReadOnlyDictionary<string, string> secretFields,
        bool? enableAfterSave,
        bool? isTestModeOverride,
        McpProposalExecuteContext context,
        CancellationToken ct = default) => WorkAsync(proposal, context);

    private async Task<CrudResult<object>> WorkAsync(McpActionProposal proposal, McpProposalExecuteContext context) =>
        await work(proposal, context) ?? new CrudResult<object> { ResultObject = new { applied = true } };
}
