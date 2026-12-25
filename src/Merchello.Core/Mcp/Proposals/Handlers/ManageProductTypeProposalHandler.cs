using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ManageProductTypeProposalHandler(
    IProductTypeService productTypeService,
    SlugHelper? slugHelper = null) : IMcpProposalHandler
{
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
        if (!McpProposalArguments<ProductTypePayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        if (string.IsNullOrWhiteSpace(payload.Name))
        {
            return McpProposalResult.Rejected("name is required.");
        }

        ProductType? existing = null;
        if (payload.Id.HasValue)
        {
            existing = (await productTypeService.GetProductTypes(ct)).FirstOrDefault(t => t.Id == payload.Id.Value);
            if (existing == null)
            {
                return McpProposalResult.Rejected($"ProductType '{payload.Id}' was not found.");
            }
        }

        IReadOnlyList<string> targetIds = existing != null ? [$"productType:{existing.Id:D}"] : [];
        var payloadJson = McpProposalJson.Serialize(existing != null ? args.ToChangePayload() : args.ToCreatePayload());
        using var payloadDoc = JsonDocument.Parse(payloadJson);

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = existing != null ? $"Update Product Type: {McpProposalText.Quote(payload.Name)}" : $"Create Product Type: {McpProposalText.Quote(payload.Name)}",
                Summary = $"{(existing != null ? "Update" : "Create")} product type {McpProposalText.Quote(payload.Name)}.",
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
        var change = payload.Deserialize<ProductTypePayload>(McpProposalJson.Options)!;
        if (!change.Id.HasValue)
        {
            return McpProposalState.ForNew($"ProductType: {change.Name}");
        }

        var existing = (await productTypeService.GetProductTypes(ct)).FirstOrDefault(t => t.Id == change.Id.Value);
        if (existing == null)
        {
            return null;
        }

        var label = $"ProductType: {existing.Name}";
        var newAlias = (slugHelper ?? new SlugHelper()).GenerateSlug(change.Name);
        return McpProposalState.ForExisting(
            label,
            McpProposalJson.ToObject(new ProductTypePayload { Id = existing.Id, Name = existing.Name ?? string.Empty }),
            newAlias == existing.Alias
                ? null
                :
                [
                    new McpProposalChangeItem
                    {
                        Entity = label,
                        Field = "Alias",
                        OldValue = existing.Alias,
                        NewValue = newAlias,
                        Note = "The alias is made from the name."
                    }
                ]);
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        var all = await productTypeService.GetProductTypes(ct);
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(all.OrderBy(t => t.Id).Select(t => new { t.Id, t.Name }).ToList()));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var payload = JsonSerializer.Deserialize<ProductTypePayload>(proposal.PayloadJson ?? "{}", McpProposalJson.Options)!;
        var op = payload.Id.HasValue
            ? await productTypeService.UpdateProductType(payload.Id.Value, payload.Name, ct)
            : await productTypeService.CreateProductType(payload.Name, ct);

        return op.Success && op.ResultObject != null
            ? McpProposalResult.Applied(new { id = op.ResultObject.Id, name = op.ResultObject.Name, alias = op.ResultObject.Alias })
            : McpProposalResult.NotApplied(op, "Product type operation failed.");
    }

    private sealed class ProductTypePayload
    {
        public Guid? Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }
}
