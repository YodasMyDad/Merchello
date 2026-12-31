using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ManageCollectionProposalHandler(IProductCollectionService collectionService) : IMcpProposalHandler
{
    public McpActionKind ActionKind => McpActionKind.ManageCollection;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool RequiresTypedConfirm => false;

    public bool RequiresGlobalResourceAuthorization(JsonElement payload, IStoreContext? storeContext) => true;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => null;

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (!McpProposalArguments<CollectionPayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        if (string.IsNullOrWhiteSpace(payload.Name))
        {
            return McpProposalResult.Rejected("name is required.");
        }

        ProductCollection? existing = null;
        if (payload.Id.HasValue)
        {
            existing = await collectionService.GetCollection(payload.Id.Value, ct);
            if (existing == null)
            {
                return McpProposalResult.Rejected($"Collection '{payload.Id}' was not found.");
            }
        }

        IReadOnlyList<string> targetIds = existing != null ? [$"collection:{existing.Id:D}"] : [];
        var payloadJson = McpProposalJson.Serialize(existing != null ? args.ToChangePayload() : args.ToCreatePayload());
        using var payloadDoc = JsonDocument.Parse(payloadJson);

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = existing != null ? $"Rename Collection: {McpProposalText.Quote(payload.Name)}" : $"Create Collection: {McpProposalText.Quote(payload.Name)}",
                Summary = $"{(existing != null ? "Update" : "Create")} product collection {McpProposalText.Quote(payload.Name)}.",
                PayloadJson = payloadJson,
                Preview = new McpProposalPreview { Skipped = args.Ignored, AffectedCount = 1 },
                TargetIds = targetIds,
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct),
                RequiresTypedConfirm = false,
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var change = payload.Deserialize<CollectionPayload>(McpProposalJson.Options)!;
        if (!change.Id.HasValue)
        {
            return McpProposalState.ForNew($"ProductCollection: {change.Name}");
        }

        var existing = await collectionService.GetCollection(change.Id.Value, ct);
        return existing == null
            ? null
            : new McpProposalState
            {
                Current = McpProposalJson.ToObject(new CollectionPayload { Id = existing.Id, Name = existing.Name ?? string.Empty }),
                EntityLabels = new Dictionary<string, string> { [string.Empty] = $"ProductCollection: {existing.Name}" },
                Notes = string.IsNullOrWhiteSpace(existing.Slug)
                    ? new Dictionary<string, string> { ["name"] = "The collection has no slug yet, and gets one made from this name." }
                    : new Dictionary<string, string>()
            };
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        if (payload.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && Guid.TryParse(idEl.GetString(), out var id))
        {
            var existing = await collectionService.GetCollection(id, ct);
            object snap = existing == null ? new { missing = true, id } : new { missing = false, existing.Id, existing.Name };
            return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snap));
        }

        var all = await collectionService.GetProductCollections(ct);
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(all.OrderBy(c => c.Id).Select(c => new { c.Id, c.Name }).ToList()));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var payload = JsonSerializer.Deserialize<CollectionPayload>(proposal.PayloadJson ?? "{}", McpProposalJson.Options)!;
        var op = payload.Id.HasValue
            ? await collectionService.UpdateProductCollection(payload.Id.Value, payload.Name, ct)
            : await collectionService.CreateProductCollection(payload.Name, ct);

        return op.Success && op.ResultObject != null
            ? McpProposalResult.Applied(new { id = op.ResultObject.Id, name = op.ResultObject.Name })
            : McpProposalResult.NotApplied(op, "Collection operation failed.");
    }

    private sealed class CollectionPayload
    {
        public Guid? Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }
}
