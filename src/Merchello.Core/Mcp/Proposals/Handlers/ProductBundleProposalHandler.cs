using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ProductBundleProposalHandler(
    IProductBundleService bundleService,
    IProductService? productService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpProposalHandler
{
    private const int MaxComponentsPerBundle = 100;
    private const int MaxComponentQuantity = 100_000;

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

        var components = payload.Components ?? [];
        if (components.Count > MaxComponentsPerBundle)
        {
            result.AddErrorMessage($"At most {MaxComponentsPerBundle} bundle components may be staged.");
            return result;
        }

        if (payload.IsBundle && components.Count == 0)
        {
            result.AddErrorMessage("At least one bundle component is required when isBundle is true.");
            return result;
        }

        if (components.Any(c => c == null || c.ComponentProductId == Guid.Empty || c.Quantity <= 0 || c.Quantity > MaxComponentQuantity))
        {
            result.AddErrorMessage($"Every bundle component requires a valid componentProductId UUID and quantity between 1 and {MaxComponentQuantity}.");
            return result;
        }

        if (components.Any(c => c.ComponentProductId == payload.ProductId))
        {
            result.AddErrorMessage("A product bundle cannot include itself as a component.");
            return result;
        }

        // Prevent integer overflow when duplicate component product IDs are summed
        foreach (var group in components.GroupBy(c => c.ComponentProductId))
        {
            long totalQty = 0;
            foreach (var item in group)
            {
                totalQty += item.Quantity;
                if (totalQty > MaxComponentQuantity)
                {
                    result.AddErrorMessage($"Combined quantity for component '{group.Key:D}' exceeds maximum allowed ({MaxComponentQuantity}).");
                    return result;
                }
            }
        }

        var storeError = await ValidateStoreCatalogScopeAsync(payload.ProductId, components, ct);
        if (storeError != null)
        {
            result.AddErrorMessage(storeError);
            return result;
        }

        var existing = await bundleService.GetBundleConfigAsync(payload.ProductId, ct: ct);
        if (existing == null)
        {
            result.AddErrorMessage($"Product '{payload.ProductId}' was not found.");
            return result;
        }

        payload.Components = components;

        var targetIds = new List<string> { $"product-bundle:{payload.ProductId:D}" };
        var changes = new List<McpProposalChangeItem>
        {
            new()
            {
                Entity = "ProductBundle",
                Field = "Configuration",
                Operation = "update",
                OldValue = $"IsBundle={existing.IsBundle}, Mode={existing.FulfilmentMode}, Components={existing.Components.Count}",
                NewValue = $"IsBundle={payload.IsBundle}, Mode={payload.FulfilmentMode}, Components={components.Count}"
            }
        };

        foreach (var component in components.Take(25))
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = "ProductBundleComponent",
                Field = component.ComponentProductId.ToString("D"),
                Operation = "set",
                NewValue = $"Qty={component.Quantity}, Optional={component.IsOptional}" +
                           (component.PriceAdjustment.HasValue ? $", PriceAdjustment={component.PriceAdjustment.Value:0.00}" : string.Empty)
            });
        }

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Configure Product Bundle: {payload.ProductId:D}",
            Summary = payload.IsBundle
                ? $"Configure product as {payload.FulfilmentMode} bundle with {components.Count} component(s)."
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
        var productId = payload.TryGetProperty("productId", out var idEl) && idEl.ValueKind == JsonValueKind.String && Guid.TryParse(idEl.GetString(), out var parsed)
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
        if (payload == null || payload.ProductId == Guid.Empty)
        {
            result.AddErrorMessage("Invalid product bundle payload.");
            return result;
        }

        var components = (payload.Components ?? []).Where(c => c != null).ToList();
        var storeError = await ValidateStoreCatalogScopeAsync(payload.ProductId, components, ct);
        if (storeError != null)
        {
            result.AddErrorMessage(storeError);
            return result;
        }

        var saved = await bundleService.SaveBundleConfigAsync(payload.ProductId, new SaveProductBundleConfigDto
        {
            IsBundle = payload.IsBundle,
            FulfilmentMode = payload.FulfilmentMode,
            Components = components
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

    private async Task<string?> ValidateStoreCatalogScopeAsync(
        Guid bundleProductId,
        IReadOnlyCollection<ProductBundleComponentInputDto> components,
        CancellationToken ct)
    {
        if (multiStoreService == null || storeContext == null || storeContext.IsAllStoresScope || storeContext.CurrentStoreId == Guid.Empty)
        {
            return null;
        }

        var allowedRootIds = await multiStoreService.GetAllowedProductRootIdsAsync(storeContext.CurrentStoreId, ct);
        if (allowedRootIds == null)
        {
            return null;
        }

        if (productService == null)
        {
            return $"Product '{bundleProductId}' was not found.";
        }

        var variantIds = new HashSet<Guid> { bundleProductId };
        foreach (var component in components)
        {
            if (component.ComponentProductId != Guid.Empty)
            {
                variantIds.Add(component.ComponentProductId);
            }
        }

        var variants = await productService.GetVariantsByIds(variantIds, ct);
        var byId = variants.ToDictionary(v => v.Id);

        if (!byId.TryGetValue(bundleProductId, out var bundleVariant) || !allowedRootIds.Contains(bundleVariant.ProductRootId))
        {
            return $"Product '{bundleProductId}' was not found.";
        }

        foreach (var component in components)
        {
            if (!byId.TryGetValue(component.ComponentProductId, out var compVariant) || !allowedRootIds.Contains(compVariant.ProductRootId))
            {
                return $"Bundle component product '{component.ComponentProductId}' was not found.";
            }
        }

        return null;
    }

    private sealed class BundlePayload
    {
        public Guid ProductId { get; set; }
        public bool IsBundle { get; set; } = true;
        public BundleFulfilmentMode FulfilmentMode { get; set; } = BundleFulfilmentMode.PrePacked;
        public List<ProductBundleComponentInputDto>? Components { get; set; }
    }
}
