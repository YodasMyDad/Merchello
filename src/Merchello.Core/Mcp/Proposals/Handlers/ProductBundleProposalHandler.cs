using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ProductBundleProposalHandler(IProductBundleService bundleService) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public McpActionKind ActionKind => McpActionKind.ProductBundle;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool RequiresTypedConfirm => false;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => null;

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpStagedProposalData>();
        BundlePayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<BundlePayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid product bundle arguments: {ex.Message}");
            return result;
        }

        if (payload == null || payload.ProductId == Guid.Empty)
        {
            result.AddErrorMessage("A valid productId UUID is required.");
            return result;
        }

        var existing = await bundleService.GetBundleConfigAsync(payload.ProductId, ct: ct);
        if (existing == null)
        {
            result.AddErrorMessage($"Product '{payload.ProductId}' was not found.");
            return result;
        }

        if (payload.IsBundle && payload.Components.Count == 0)
        {
            result.AddErrorMessage("At least one bundle component is required when isBundle is true.");
            return result;
        }

        if (payload.Components.Any(c => c.ComponentProductId == payload.ProductId))
        {
            result.AddErrorMessage("A product bundle cannot include itself as a component.");
            return result;
        }

        if (payload.Components.Any(c => c.ComponentProductId == Guid.Empty || c.Quantity <= 0))
        {
            result.AddErrorMessage("Every bundle component requires a valid componentProductId UUID and positive quantity.");
            return result;
        }

        var targetIds = new List<string> { $"product-bundle:{payload.ProductId:D}" };
        var changes = new List<McpProposalChangeItem>
        {
            new()
            {
                Entity = "ProductBundle",
                Field = "Configuration",
                Operation = "update",
                OldValue = $"IsBundle={existing.IsBundle}, Mode={existing.FulfilmentMode}, Components={existing.Components.Count}",
                NewValue = $"IsBundle={payload.IsBundle}, Mode={payload.FulfilmentMode}, Components={payload.Components.Count}"
            }
        };

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Configure Product Bundle: {payload.ProductId:D}",
            Summary = payload.IsBundle
                ? $"Configure product as {payload.FulfilmentMode} bundle with {payload.Components.Count} component(s)."
                : "Disable bundle configuration on product.",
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
        var productId = payload.TryGetProperty("productId", out var idEl) && Guid.TryParse(idEl.GetString(), out var parsed)
            ? parsed
            : Guid.Empty;
        var existing = productId != Guid.Empty ? await bundleService.GetBundleConfigAsync(productId, ct: ct) : null;
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(existing, JsonOptions));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<BundlePayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid product bundle payload.");
            return result;
        }

        var saved = await bundleService.SaveBundleConfigAsync(payload.ProductId, new SaveProductBundleConfigDto
        {
            IsBundle = payload.IsBundle,
            FulfilmentMode = payload.FulfilmentMode,
            Components = payload.Components
        }, ct);

        if (!saved.Success || saved.ResultObject == null)
        {
            foreach (var msg in saved.Messages) result.Messages.Add(msg);
            if (result.Success) result.AddErrorMessage("Failed to save product bundle configuration.");
            return result;
        }

        result.ResultObject = new
        {
            productId = payload.ProductId,
            isBundle = saved.ResultObject.IsBundle,
            fulfilmentMode = saved.ResultObject.FulfilmentMode.ToString(),
            componentCount = saved.ResultObject.Components.Count
        };
        return result;
    }

    private sealed class BundlePayload
    {
        public Guid ProductId { get; set; }
        public bool IsBundle { get; set; } = true;
        public BundleFulfilmentMode FulfilmentMode { get; set; } = BundleFulfilmentMode.PrePacked;
        public List<ProductBundleComponentInputDto> Components { get; set; } = [];
    }
}
