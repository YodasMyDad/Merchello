using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ManageProductTypeProposalHandler(IProductTypeService productTypeService) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public McpActionKind ActionKind => McpActionKind.ManageProductType;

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
        ProductTypePayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<ProductTypePayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid product type arguments: {ex.Message}");
            return result;
        }

        if (payload == null || string.IsNullOrWhiteSpace(payload.Name))
        {
            result.AddErrorMessage("name is required.");
            return result;
        }

        payload.Name = payload.Name.Trim();
        var existingTypes = await productTypeService.GetProductTypes(ct);
        var targetIds = new List<string>();
        var changes = new List<McpProposalChangeItem>();

        if (payload.Id.HasValue)
        {
            var existing = existingTypes.FirstOrDefault(t => t.Id == payload.Id.Value);
            if (existing == null)
            {
                result.AddErrorMessage($"ProductType '{payload.Id}' was not found.");
                return result;
            }

            targetIds.Add($"productType:{existing.Id:D}");
            changes.Add(new McpProposalChangeItem
            {
                Entity = "ProductType",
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
                Entity = "ProductType",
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
            Title = payload.Id.HasValue ? $"Update Product Type: {payload.Name}" : $"Create Product Type: {payload.Name}",
            Summary = $"{(payload.Id.HasValue ? "Update" : "Create")} product type '{payload.Name}'.",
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
        var all = await productTypeService.GetProductTypes(ct);
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(all.OrderBy(t => t.Id).Select(t => new { t.Id, t.Name }).ToList(), JsonOptions));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<ProductTypePayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid product type payload.");
            return result;
        }

        var op = payload.Id.HasValue
            ? await productTypeService.UpdateProductType(payload.Id.Value, payload.Name, ct)
            : await productTypeService.CreateProductType(payload.Name, ct);

        if (!op.Success || op.ResultObject == null)
        {
            foreach (var msg in op.Messages) result.Messages.Add(msg);
            if (result.Success) result.AddErrorMessage("Product type operation failed.");
            return result;
        }

        result.ResultObject = new { id = op.ResultObject.Id, name = op.ResultObject.Name, alias = op.ResultObject.Alias };
        return result;
    }

    private sealed class ProductTypePayload
    {
        public Guid? Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }
}
