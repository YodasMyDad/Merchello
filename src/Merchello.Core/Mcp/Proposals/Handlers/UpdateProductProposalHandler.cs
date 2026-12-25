using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Authorization;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class UpdateProductProposalHandler(
    IProductService productService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IProductCollectionService? collectionService = null,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null) : IMcpProposalHandler
{
    public McpActionKind ActionKind => McpActionKind.UpdateProduct;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool RequiresTypedConfirm => false;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => null;

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (!McpProposalArguments<UpdateProductPayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        if (payload.ProductRootId == Guid.Empty)
        {
            return McpProposalResult.Rejected("productRootId is required.");
        }

        var root = await LoadRootAsync(payload.ProductRootId, ct);
        if (root == null)
        {
            return McpProposalResult.Rejected($"ProductRoot '{payload.ProductRootId}' was not found.");
        }

        var (_, allowedWarehouseIds) = await ResolveStoreRestrictionsAsync(ct);
        var changePayload = args.ToChangePayload("variantUpdates", "stockUpdates");
        if (changePayload["rootUpdates"] is JsonObject rootChange)
        {
            var rootError = await PrepareRootChangeAsync(rootChange, payload.RootUpdates!, root, allowedWarehouseIds, ct);
            if (rootError != null)
            {
                return McpProposalResult.Rejected(rootError);
            }
        }

        var variantUpdates = payload.VariantUpdates ?? [];
        if (variantUpdates.GroupBy(v => v.VariantId).Any(g => g.Count() > 1))
        {
            return McpProposalResult.Rejected("variantUpdates lists a variant more than once.");
        }

        var targetIds = new List<string> { $"productRoot:{root.Id:D}" };
        var variants = (await productService.GetVariantsByIds(variantUpdates.Select(v => v.VariantId), ct))
            .Where(v => v.ProductRootId == root.Id)
            .ToDictionary(v => v.Id);
        for (var i = 0; i < variantUpdates.Count; i++)
        {
            var update = variantUpdates[i];
            if (!variants.TryGetValue(update.VariantId, out var variant))
            {
                return McpProposalResult.Rejected($"Variant '{update.VariantId}' does not belong to ProductRoot '{root.Id}'.");
            }

            var variantError = PrepareVariantChange(changePayload["variantUpdates"]![i]!.AsObject(), update, variant, allowedWarehouseIds);
            if (variantError != null)
            {
                return McpProposalResult.Rejected($"{McpProposalText.Quote(McpVariantChanges.Label(variant))}: {variantError}");
            }

            targetIds.Add($"product:{variant.Id:D}");
        }

        var payloadJson = McpProposalJson.Serialize(changePayload);
        using var payloadDoc = JsonDocument.Parse(payloadJson);

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = $"Update Product: {McpProposalText.Quote(root.RootName)}",
                Summary = $"Update product {McpProposalText.Quote(root.RootName)}" +
                          (variantUpdates.Count > 0 ? $" and {variantUpdates.Count} of its variants." : "."),
                PayloadJson = payloadJson,
                Preview = new McpProposalPreview
                {
                    Skipped = args.Ignored,
                    Warnings = await McpProductWarnings.FindAsync(
                        efCoreScopeProvider,
                        variantUpdates.Where(v => v.StockUpdates?.Count > 0 || v.AvailableForPurchase == true || v.CanPurchase == true).Select(v => v.VariantId).ToList(),
                        ct),
                    AffectedCount = Math.Max(1, variantUpdates.Count)
                },
                TargetIds = targetIds,
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct),
                RequiresTypedConfirm = false,
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var change = JsonObject.Create(payload);
        var root = Guid.TryParse(change?["productRootId"]?.ToString(), out var rootId)
            ? await LoadRootAsync(rootId, ct)
            : null;
        if (change == null || root == null)
        {
            return null;
        }

        var (_, allowedWarehouseIds) = await ResolveStoreRestrictionsAsync(ct);
        var effects = new List<McpProposalChangeItem>();
        var labels = new Dictionary<string, string> { [string.Empty] = $"Product: {root.RootName}" };
        var current = new JsonObject
        {
            ["productRootId"] = root.Id.ToString("D"),
            ["rootUpdates"] = McpProposalJson.ToObject(ToPayload(root, allowedWarehouseIds))
        };

        var variantChanges = (change["variantUpdates"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var variants = (await productService.GetVariantsByIds(root.Products.Select(p => p.Id), ct)).ToDictionary(v => v.Id);
        if (change["rootUpdates"]?["rootName"]?.ToString() is { } newName &&
            variants.Count == 1 && variants.Values.First() is var single && single.Name != newName &&
            !variantChanges.Any(v => v.ContainsKey("name")))
        {
            effects.Add(new McpProposalChangeItem
            {
                Entity = McpVariantChanges.Label(single),
                Field = "Name",
                OldValue = single.Name,
                NewValue = newName,
                Note = "The only variant of a product has the product's name."
            });
        }

        var currentVariants = new JsonArray();
        for (var i = 0; i < variantChanges.Count; i++)
        {
            var variantChange = variantChanges[i];
            if (!Guid.TryParse(variantChange["variantId"]?.ToString(), out var variantId) ||
                !variants.TryGetValue(variantId, out var variant))
            {
                return null;
            }

            labels[$"variantUpdates[{i}]"] = McpVariantChanges.Label(variant);
            effects.AddRange(McpVariantChanges.SaleDateEffects(variant, variantChange));

            var currentStock = new JsonArray();
            var stockChanges = (variantChange["stockUpdates"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            for (var j = 0; j < stockChanges.Count; j++)
            {
                var warehouseId = Guid.Parse(stockChanges[j]["warehouseId"]!.ToString());
                labels[$"variantUpdates[{i}].stockUpdates[{j}]"] = McpVariantChanges.StockLabel(variant, warehouseId);
                currentStock.Add(McpVariantChanges.CurrentStock(variant, warehouseId));
            }

            var currentVariant = McpVariantChanges.Current(variant);
            currentVariant["stockUpdates"] = currentStock;
            currentVariants.Add(currentVariant);
        }

        current["variantUpdates"] = currentVariants;
        effects.AddRange(await ReadDefaultVariantEffectsAsync(root, change, variantChanges, allowedWarehouseIds, ct));
        var notes = new Dictionary<string, string>();
        if (change["rootUpdates"]?["warehouseIds"] is JsonArray { Count: > 1 })
        {
            notes["rootUpdates.warehouseIds"] = McpVariantChanges.WarehouseOrderNote;
        }

        return new McpProposalState { Current = current, EntityLabels = labels, Notes = notes, Effects = effects };
    }

    private async Task<IEnumerable<McpProposalChangeItem>> ReadDefaultVariantEffectsAsync(
        ProductRoot root,
        JsonObject change,
        IReadOnlyList<JsonObject> variantChanges,
        IReadOnlySet<Guid>? allowedWarehouseIds,
        CancellationToken ct)
    {
        if (variantChanges.Count == 0 || root.Products.Count < 2)
        {
            return [];
        }

        // Warehouses outside the active store stay as they are
        var warehouseIds = root.ProductRootWarehouses.Select(w => w.WarehouseId).ToHashSet();
        if (change["rootUpdates"] is JsonObject rootChange && rootChange.ContainsKey("warehouseIds"))
        {
            warehouseIds.RemoveWhere(id => allowedWarehouseIds == null || allowedWarehouseIds.Contains(id));
            warehouseIds.UnionWith((rootChange["warehouseIds"] as JsonArray ?? []).Select(id => Guid.Parse(id!.ToString())));
        }

        var variants = await productService.GetVariantsByIds(root.Products.Select(p => p.Id), ct);
        return McpDefaultVariantForecast.Effects(variants, warehouseIds, variantChanges);
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        var rootId = payload.TryGetProperty("productRootId", out var rEl) && Guid.TryParse(rEl.GetString(), out var id)
            ? id
            : Guid.Empty;
        var root = await productService.GetProductRoot(rootId, includeProducts: true, includeWarehouses: true, ct);
        object snapshot = root == null
            ? new { missing = true, rootId }
            : new
            {
                missing = false,
                root.Id,
                root.RootName,
                root.Description,
                root.TaxGroupId,
                root.ProductTypeId,
                Variants = root.Products.OrderBy(p => p.Id).Select(p => new
                {
                    p.Id,
                    p.Name,
                    p.Sku,
                    p.Price,
                    p.CostOfGoods,
                    p.OnSale,
                    p.AvailableForPurchase,
                    p.DateUpdated
                }).ToList()
            };

        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snapshot));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var change = JsonNode.Parse(proposal.PayloadJson ?? "{}")!.AsObject();
        var root = Guid.TryParse(change["productRootId"]?.ToString(), out var rootId)
            ? await LoadRootAsync(rootId, ct)
            : null;
        if (root == null)
        {
            return McpProposalResult.NotApplied($"ProductRoot '{rootId}' was not found.");
        }

        var variantChanges = (change["variantUpdates"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var (_, allowedWarehouseIds) = await ResolveStoreRestrictionsAsync(ct);
        if (allowedWarehouseIds != null && StockWarehouseIds(variantChanges).Any(id => !allowedWarehouseIds.Contains(id)))
        {
            return McpProposalResult.NotApplied("One or more specified stock warehouses are not available in the active store.");
        }

        var checkedState = context.CheckedState?.Current;
        var progress = context.Progress;
        if (change["rootUpdates"] is JsonObject { Count: > 0 } rootChange)
        {
            progress.AddStep(
                $"product {McpProposalText.Quote(root.RootName)}",
                "Failed to update product.",
                () =>
                {
                    var update = ToRootUpdate(rootChange);
                    update.CheckBeforeSave = now => McpProposalSaveGuard.FindChange(
                        checkedState?["rootUpdates"] as JsonObject,
                        McpProposalJson.ToObject(ToPayload(now, allowedWarehouseIds)),
                        rootChange.Select(p => p.Key));
                    return productService.UpdateProductRoot(root.Id, update, ct);
                });
        }

        var newRootName = change["rootUpdates"]?["rootName"]?.ToString();
        for (var i = 0; i < variantChanges.Count; i++)
        {
            var variantChange = variantChanges[i];
            var checkedValues = McpProposalSaveGuard.Item(checkedState, "variantUpdates", i);
            if (checkedValues != null && newRootName != null && root.Products.Count == 1)
            {
                // The step before this one gave the only variant the new name of the product
                checkedValues["name"] = newRootName;
            }

            var variantId = Guid.Parse(variantChange["variantId"]!.ToString());
            var variant = root.Products.FirstOrDefault(p => p.Id == variantId);
            progress.AddStep(
                $"variant {McpProposalText.Quote(variant?.Name ?? variantId.ToString("D"))}",
                "Failed to update variant.",
                () => productService.UpdateVariant(root.Id, variantId, McpVariantChanges.ToUpdate(variantChange, checkedValues), ct));
        }

        if (await progress.RunStepsAsync() is { } failed)
        {
            return failed;
        }

        return McpProposalResult.Applied(new { applied = true, productRootId = root.Id, updatedVariants = variantChanges.Count });
    }

    private async Task<ProductRoot?> LoadRootAsync(Guid productRootId, CancellationToken ct)
    {
        var (allowedRootIds, _) = await ResolveStoreRestrictionsAsync(ct);
        return allowedRootIds != null && !allowedRootIds.Contains(productRootId)
            ? null
            : await productService.GetProductRoot(productRootId, includeProducts: true, includeWarehouses: true, ct);
    }

    /// <summary>
    /// Checks the changes of the product itself and makes them say exactly what will be saved.
    /// </summary>
    private async Task<string?> PrepareRootChangeAsync(
        JsonObject change,
        ProductRootChange requested,
        ProductRoot root,
        IReadOnlySet<Guid>? allowedWarehouseIds,
        CancellationToken ct)
    {
        var cannotBeCleared = new[] { "rootName", "taxGroupId", "productTypeId" }
            .FirstOrDefault(name => McpProposalJson.IsCleared(change, name));
        if (cannotBeCleared != null)
        {
            return $"{cannotBeCleared} cannot be cleared. Leave it out to keep its value.";
        }

        if (change.ContainsKey("warehouseIds"))
        {
            var warehouseIds = (requested.WarehouseIds ?? []).Distinct().ToList();
            foreach (var warehouseId in warehouseIds)
            {
                if (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(warehouseId))
                {
                    return $"Warehouse '{warehouseId}' is not available in the active store.";
                }
            }

            change["warehouseIds"] = ToJson(warehouseIds);
        }

        if (change.ContainsKey("collectionIds"))
        {
            // Only manual collections are assigned by hand; a product stays in its automated ones.
            var requestedIds = (requested.CollectionIds ?? []).ToHashSet();
            var currentIds = root.Collections.Select(c => c.Id).ToHashSet();
            var addedIds = requestedIds.Where(id => !currentIds.Contains(id)).ToList();
            if (addedIds.Count > 0 && collectionService != null)
            {
                var found = await collectionService.GetCollectionsByIds(addedIds, ct);
                var invalid = addedIds
                    .Where(id => found.All(c => c.Id != id || c.CollectionType != CollectionType.Manual))
                    .Select(id => (Guid?)id)
                    .FirstOrDefault();
                if (invalid.HasValue)
                {
                    return $"Collection '{invalid}' was not found or adds its products automatically.";
                }
            }

            requestedIds.UnionWith(root.Collections.Where(c => c.CollectionType != CollectionType.Manual).Select(c => c.Id));
            change["collectionIds"] = ToJson(requestedIds.Order());
        }

        return null;
    }

    private static string? PrepareVariantChange(
        JsonObject change,
        VariantChange requested,
        Product variant,
        IReadOnlySet<Guid>? allowedWarehouseIds)
    {
        var cannotBeCleared = new[] { "name", "price", "costOfGoods", "onSale", "availableForPurchase", "canPurchase" }
            .FirstOrDefault(name => McpProposalJson.IsCleared(change, name));
        if (cannotBeCleared != null)
        {
            return $"{cannotBeCleared} cannot be cleared. Leave it out to keep its value.";
        }

        if (requested.Price < 0m || requested.CostOfGoods < 0m || requested.PreviousPrice < 0m)
        {
            return "price, costOfGoods and previousPrice cannot be negative.";
        }

        var stockUpdates = requested.StockUpdates ?? [];
        if (stockUpdates.GroupBy(s => s.WarehouseId).Any(g => g.Count() > 1))
        {
            return "stockUpdates lists a warehouse more than once.";
        }

        for (var i = 0; i < stockUpdates.Count; i++)
        {
            var stock = stockUpdates[i];
            if (stock.WarehouseId == Guid.Empty ||
                (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(stock.WarehouseId)))
            {
                return $"Warehouse '{stock.WarehouseId}' is not available in the active store.";
            }

            if (stock.Stock < 0)
            {
                return "stock cannot be negative.";
            }

            var stockChange = change["stockUpdates"]![i]!.AsObject();
            if (McpProposalJson.IsCleared(stockChange, "stock") || McpProposalJson.IsCleared(stockChange, "trackStock"))
            {
                return "stock and trackStock cannot be cleared. Leave them out to keep their values.";
            }

            McpVariantChanges.CompleteStockChange(stockChange, variant, stock.WarehouseId);
        }

        return null;
    }

    private static UpdateProductRootDto ToRootUpdate(JsonObject change)
    {
        var update = McpProposalJson.Read<UpdateProductRootDto>(change);
        update.Description = McpProposalJson.IsCleared(change, "description") ? string.Empty : update.Description;
        update.PageTitle = McpProposalJson.IsCleared(change, "pageTitle") ? string.Empty : update.PageTitle;
        update.MetaDescription = McpProposalJson.IsCleared(change, "metaDescription") ? string.Empty : update.MetaDescription;
        update.ShoppingFeedBrand = McpProposalJson.IsCleared(change, "shoppingFeedBrand") ? string.Empty : update.ShoppingFeedBrand;
        update.GoogleShoppingFeedCategory = McpProposalJson.IsCleared(change, "googleShoppingFeedCategory")
            ? string.Empty
            : update.GoogleShoppingFeedCategory;
        update.CollectionIds = McpProposalJson.IsCleared(change, "collectionIds") ? [] : update.CollectionIds;
        update.WarehouseIds = McpProposalJson.IsCleared(change, "warehouseIds") ? [] : update.WarehouseIds;
        return update;
    }

    private static ProductRootChange ToPayload(ProductRoot root, IReadOnlySet<Guid>? allowedWarehouseIds) => new()
    {
        RootName = root.RootName,
        Description = root.Description,
        PageTitle = root.PageTitle,
        MetaDescription = root.MetaDescription,
        TaxGroupId = root.TaxGroupId,
        ProductTypeId = root.ProductTypeId,
        CollectionIds = root.Collections.Select(c => c.Id).Order().ToList(),
        WarehouseIds = root.ProductRootWarehouses
            .Where(w => allowedWarehouseIds == null || allowedWarehouseIds.Contains(w.WarehouseId))
            .OrderBy(w => w.PriorityOrder)
            .Select(w => w.WarehouseId)
            .ToList(),
        ShoppingFeedBrand = root.ShoppingFeedBrand,
        GoogleShoppingFeedCategory = root.GoogleShoppingFeedCategory
    };

    private static IEnumerable<Guid> StockWarehouseIds(IEnumerable<JsonObject> variantChanges) =>
        variantChanges
            .SelectMany(v => v["stockUpdates"] as JsonArray ?? [])
            .Select(s => Guid.Parse(s!["warehouseId"]!.ToString()));

    private static JsonArray ToJson(IEnumerable<Guid> ids) =>
        new(ids.Select(id => (JsonNode?)JsonValue.Create(id.ToString("D"))).ToArray());

    private async Task<(IReadOnlySet<Guid>? AllowedProductRootIds, IReadOnlySet<Guid>? AllowedWarehouseIds)> ResolveStoreRestrictionsAsync(
        CancellationToken ct)
    {
        if (storeContext == null || multiStoreService == null)
        {
            return (null, null);
        }

        var allowedRoots = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        var allowedWarehouses = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);
        return (allowedRoots, allowedWarehouses);
    }

    private sealed class UpdateProductPayload
    {
        public Guid ProductRootId { get; set; }
        public ProductRootChange? RootUpdates { get; set; }
        public List<VariantChange>? VariantUpdates { get; set; }
    }

    private sealed class ProductRootChange
    {
        public string? RootName { get; set; }
        public string? Description { get; set; }
        public string? PageTitle { get; set; }
        public string? MetaDescription { get; set; }
        public Guid? TaxGroupId { get; set; }
        public Guid? ProductTypeId { get; set; }
        public List<Guid>? CollectionIds { get; set; }
        public List<Guid>? WarehouseIds { get; set; }
        public string? ShoppingFeedBrand { get; set; }
        public string? GoogleShoppingFeedCategory { get; set; }
    }

    private sealed class VariantChange
    {
        public Guid VariantId { get; set; }
        public string? Name { get; set; }
        public string? Sku { get; set; }
        public string? Gtin { get; set; }
        public decimal? Price { get; set; }
        public decimal? CostOfGoods { get; set; }
        public bool? OnSale { get; set; }
        public decimal? PreviousPrice { get; set; }
        public bool? AvailableForPurchase { get; set; }
        public bool? CanPurchase { get; set; }
        public string? HsCode { get; set; }
        public List<StockChange>? StockUpdates { get; set; }
    }

    private sealed class StockChange
    {
        public Guid WarehouseId { get; set; }
        public int? Stock { get; set; }
        public int? ReorderPoint { get; set; }
        public bool? TrackStock { get; set; }
    }
}
