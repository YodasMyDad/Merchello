using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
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
        if (!McpProposalArguments<BundlePayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        if (payload.ProductId == Guid.Empty)
        {
            return McpProposalResult.Rejected("A valid productId UUID is required.");
        }

        if (args.FirstNull("isBundle", "fulfilmentMode") is { } field)
        {
            return McpProposalResult.Rejected($"{field} cannot be cleared. Leave it out to keep its value.");
        }

        var components = payload.Components ?? [];
        if (components.Count > MaxComponentsPerBundle)
        {
            return McpProposalResult.Rejected($"At most {MaxComponentsPerBundle} bundle components may be staged.");
        }

        if (components.Any(c => c == null || c.ComponentProductId == Guid.Empty || c.Quantity <= 0 || c.Quantity > MaxComponentQuantity))
        {
            return McpProposalResult.Rejected($"Every bundle component requires a valid componentProductId UUID and quantity between 1 and {MaxComponentQuantity}.");
        }

        if (components.Any(c => c.ComponentProductId == payload.ProductId))
        {
            return McpProposalResult.Rejected("A product bundle cannot include itself as a component.");
        }

        // The service adds up components that are listed twice. Do it here, so the reviewer sees the result.
        var merged = components
            .GroupBy(c => c.ComponentProductId)
            .Select((group, index) => (Component: group.First(), Quantity: group.Sum(c => (long)c.Quantity), Index: index))
            .ToList();
        foreach (var (component, quantity, index) in merged)
        {
            if (quantity > MaxComponentQuantity)
            {
                return McpProposalResult.Rejected($"Combined quantity for component '{component.ComponentProductId:D}' exceeds maximum allowed ({MaxComponentQuantity}).");
            }

            component.Quantity = (int)quantity;
            component.SortOrder = component.SortOrder != 0 ? component.SortOrder : index;
        }

        var storeError = await ValidateStoreCatalogScopeAsync(payload.ProductId, components, ct);
        if (storeError != null)
        {
            return McpProposalResult.Rejected(storeError);
        }

        var existing = await bundleService.GetBundleConfigAsync(payload.ProductId, ct: ct);
        if (existing == null)
        {
            return McpProposalResult.Rejected($"Product '{payload.ProductId}' was not found.");
        }

        var isBundle = payload.IsBundle ?? existing.IsBundle;
        if (!isBundle && components.Count > 0 && payload.IsBundle == null)
        {
            return McpProposalResult.Rejected("This product is not a bundle yet. Send isBundle true together with the components.");
        }

        if (isBundle && (args.Has("components") ? components.Count : existing.Components.Count) == 0)
        {
            return McpProposalResult.Rejected("At least one bundle component is required when isBundle is true.");
        }

        payload.Components = merged.Select(m => m.Component).OrderBy(c => c.SortOrder).ToList();
        IReadOnlyList<string> targetIds = [$"product-bundle:{payload.ProductId:D}"];
        var payloadJson = McpProposalJson.Serialize(args.ToChangePayload());
        using var payloadDoc = JsonDocument.Parse(payloadJson);

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = $"Configure Product Bundle: {payload.ProductId:D}",
                Summary = isBundle
                    ? $"Configure product as {payload.FulfilmentMode ?? existing.FulfilmentMode} bundle."
                    : "Disable bundle configuration on product.",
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
        var change = payload.Deserialize<BundlePayload>(McpProposalJson.Options)!;
        var existing = await bundleService.GetBundleConfigAsync(change.ProductId, ct: ct);
        if (existing == null)
        {
            return null;
        }

        var label = $"ProductBundle: {change.ProductId:D}";
        var current = ToPayload(existing);
        var hasCalculatedCost = (change.IsBundle ?? existing.IsBundle) &&
            (change.FulfilmentMode ?? existing.FulfilmentMode) == BundleFulfilmentMode.ExplodeComponents;
        var costChange = hasCalculatedCost
            ? await ReadCostChangeAsync(label, change.ProductId, change.Components ?? current.Components ?? [], ct)
            : null;

        return McpProposalState.ForExisting(
            label,
            McpProposalJson.ToObject(current),
            costChange != null ? [costChange] : null);
    }

    /// <summary>
    /// The service always calculates the cost of a bundle that is sold as separate components.
    /// </summary>
    private async Task<McpProposalChangeItem?> ReadCostChangeAsync(
        string label,
        Guid productId,
        IReadOnlyCollection<ProductBundleComponentInputDto> components,
        CancellationToken ct)
    {
        const string note = "The cost of this kind of bundle is always calculated from its components.";
        if (productService == null)
        {
            return new McpProposalChangeItem
            {
                Entity = label,
                Field = "CostOfGoods",
                NewValue = "sum of the component costs",
                Note = note
            };
        }

        var products = (await productService.GetVariantsByIds(
                components.Select(c => c.ComponentProductId).Append(productId).Distinct().ToList(), ct))
            .ToDictionary(p => p.Id);

        var newCost = 0m;
        foreach (var component in components.Where(c => !c.IsOptional))
        {
            if (!products.TryGetValue(component.ComponentProductId, out var product))
            {
                continue;
            }

            var unitCost = product is { IsBundle: true, BundleFulfilmentMode: BundleFulfilmentMode.ExplodeComponents }
                ? await bundleService.CalculateBundleCogsAsync(product.Id, ct)
                : product.CostOfGoods;
            newCost += unitCost * component.Quantity;
        }

        var oldCost = products.GetValueOrDefault(productId)?.CostOfGoods ?? 0m;
        return newCost == oldCost
            ? null
            : new McpProposalChangeItem
            {
                Entity = label,
                Field = "CostOfGoods",
                OldValue = FormatCost(oldCost),
                NewValue = FormatCost(newCost),
                Note = note
            };
    }

    private static string FormatCost(decimal cost) => cost.ToString("0.############################", CultureInfo.InvariantCulture);

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        var productId = payload.TryGetProperty("productId", out var idEl) && idEl.ValueKind == JsonValueKind.String && Guid.TryParse(idEl.GetString(), out var parsed)
            ? parsed
            : Guid.Empty;
        var existing = productId != Guid.Empty ? await bundleService.GetBundleConfigAsync(productId, ct: ct) : null;
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(existing));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var change = JsonNode.Parse(proposal.PayloadJson ?? "{}")!.AsObject();
        var productId = McpProposalJson.Read<BundlePayload>(change).ProductId;
        var existing = await bundleService.GetBundleConfigAsync(productId, ct: ct);
        if (existing == null)
        {
            return McpProposalResult.NotApplied($"Product '{productId}' was not found.");
        }

        // The service replaces the whole configuration, so everything the payload does not name goes back unchanged.
        var payload = McpProposalJson.Overlay(ToPayload(existing), change);
        var components = payload.Components ?? [];
        var storeError = await ValidateStoreCatalogScopeAsync(productId, components, ct);
        if (storeError != null)
        {
            return McpProposalResult.NotApplied(storeError);
        }

        var saved = await bundleService.SaveBundleConfigAsync(productId, new SaveProductBundleConfigDto
        {
            IsBundle = payload.IsBundle ?? false,
            FulfilmentMode = payload.FulfilmentMode ?? BundleFulfilmentMode.PrePacked,
            Components = components
        }, ct);

        return saved.Success && saved.ResultObject != null
            ? McpProposalResult.Applied(new
            {
                productId,
                isBundle = saved.ResultObject.IsBundle,
                fulfilmentMode = saved.ResultObject.FulfilmentMode.ToString(),
                componentCount = saved.ResultObject.Components.Count
            })
            : McpProposalResult.NotApplied(saved, "Failed to save product bundle configuration.");
    }

    private static BundlePayload ToPayload(ProductBundleConfigDto bundle) => new()
    {
        ProductId = bundle.ProductId,
        IsBundle = bundle.IsBundle,
        FulfilmentMode = bundle.FulfilmentMode,
        Components = bundle.Components
            .OrderBy(c => c.SortOrder)
            .Select(c => new ProductBundleComponentInputDto
            {
                ComponentProductId = c.ComponentProductId,
                Quantity = c.Quantity,
                IsOptional = c.IsOptional,
                PriceAdjustment = c.PriceAdjustment,
                SortOrder = c.SortOrder
            })
            .ToList()
    };

    private async Task<string?> ValidateStoreCatalogScopeAsync(
        Guid bundleProductId,
        IReadOnlyCollection<ProductBundleComponentInputDto> components,
        CancellationToken ct)
    {
        var allowedRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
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
        public bool? IsBundle { get; set; }
        public BundleFulfilmentMode? FulfilmentMode { get; set; }
        public List<ProductBundleComponentInputDto>? Components { get; set; }
    }
}
