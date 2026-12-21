using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ManageCollectionProposalHandler(IProductCollectionService collectionService) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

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
        var result = new CrudResult<McpStagedProposalData>();
        CollectionPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<CollectionPayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid collection arguments: {ex.Message}");
            return result;
        }

        if (payload == null || string.IsNullOrWhiteSpace(payload.Name))
        {
            result.AddErrorMessage("name is required.");
            return result;
        }

        payload.Name = payload.Name.Trim();
        var targetIds = new List<string>();
        var changes = new List<McpProposalChangeItem>();

        if (payload.Id.HasValue)
        {
            var existing = await collectionService.GetCollection(payload.Id.Value, ct);
            if (existing == null)
            {
                result.AddErrorMessage($"Collection '{payload.Id}' was not found.");
                return result;
            }

            targetIds.Add($"collection:{existing.Id:D}");
            changes.Add(new McpProposalChangeItem
            {
                Entity = "ProductCollection",
                Field = "Name",
                Operation = "update",
                OldValue = existing.Name,
                NewValue = payload.Name
            });
        }
        else
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = "ProductCollection",
                Field = "Name",
                Operation = "create",
                NewValue = payload.Name
            });
        }

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = payload.Id.HasValue ? $"Rename Collection: {payload.Name}" : $"Create Collection: {payload.Name}",
            Summary = $"{(payload.Id.HasValue ? "Update" : "Create")} product collection '{payload.Name}'.",
            PayloadJson = payloadJson,
            Preview = new McpProposalPreview { Changes = changes, AffectedCount = 1 },
            TargetIds = targetIds,
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = false,
            RequiredPermissions = RequiredPermissions
        };

        return result;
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
            return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snap, JsonOptions));
        }

        var all = await collectionService.GetProductCollections(ct);
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(all.OrderBy(c => c.Id).Select(c => new { c.Id, c.Name }).ToList(), JsonOptions));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<CollectionPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid collection payload.");
            return result;
        }

        var op = payload.Id.HasValue
            ? await collectionService.UpdateProductCollection(payload.Id.Value, payload.Name, ct)
            : await collectionService.CreateProductCollection(payload.Name, ct);

        if (!op.Success || op.ResultObject == null)
        {
            foreach (var msg in op.Messages) result.Messages.Add(msg);
            if (result.Success) result.AddErrorMessage("Collection operation failed.");
            return result;
        }

        result.ResultObject = new { id = op.ResultObject.Id, name = op.ResultObject.Name };
        return result;
    }

    private sealed class CollectionPayload
    {
        public Guid? Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }
}
