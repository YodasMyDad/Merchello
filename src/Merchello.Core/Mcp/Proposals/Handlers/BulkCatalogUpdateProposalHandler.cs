using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Services.Interfaces;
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
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class BulkCatalogUpdateProposalHandler(
    IProductService productService,
    ITaxService taxService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IWarehouseService? warehouseService = null,
    IProductCollectionService? collectionService = null,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null) : IMcpProposalHandler
{
    public const int MaxVariantsPerBulkProposal = 100;

    public McpActionKind ActionKind => McpActionKind.BulkCatalogUpdate;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool RequiresTypedConfirm => true;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => $"UPDATE {preview.AffectedCount} VARIANTS";

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpStagedProposalData>();
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            result.AddErrorMessage("Bulk catalog update arguments are required.");
            return result;
        }

        // Explicitly reject empty or wildcard targets (e.g. "*", "all", missing array)
        if (!arguments.TryGetProperty("productIds", out var idsEl) || idsEl.ValueKind != JsonValueKind.Array)
        {
            result.AddErrorMessage("Explicit productIds[] array of variant GUIDs is required. Unscoped or wildcard bulk updates are forbidden.");
            return result;
        }

        var rawIds = new List<Guid>();
        foreach (var el in idsEl.EnumerateArray())
        {
            var str = el.ValueKind == JsonValueKind.String ? el.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(str) ||
                str == "*" ||
                str.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParse(str, out var parsed) ||
                parsed == Guid.Empty)
            {
                result.AddErrorMessage("productIds[] must contain explicit non-empty variant GUIDs. Wildcards ('*', 'all') are forbidden.");
                return result;
            }

            rawIds.Add(parsed);
        }

        var distinctIds = rawIds.Distinct().ToList();
        if (distinctIds.Count == 0)
        {
            result.AddErrorMessage("productIds[] must contain at least 1 explicit variant ID.");
            return result;
        }

        if (distinctIds.Count > MaxVariantsPerBulkProposal)
        {
            result.AddErrorMessage(
                $"Bulk catalog updates are capped at {MaxVariantsPerBulkProposal} variants per proposal (received {distinctIds.Count}). Split into smaller batches or use DataSync staging.");
            return result;
        }

        if (!McpProposalArguments<BulkCatalogArguments>.TryRead(arguments, out var args, out var argumentError))
        {
            return McpProposalResult.Rejected(argumentError);
        }

        var payload = args.Value;
        if (payload.PriceAdjustment == null &&
            !payload.TaxGroupId.HasValue &&
            !payload.AvailableForPurchase.HasValue &&
            payload.StockAdjustment == null &&
            (payload.AddCollectionIds == null || payload.AddCollectionIds.Count == 0) &&
            (payload.RemoveCollectionIds == null || payload.RemoveCollectionIds.Count == 0))
        {
            result.AddErrorMessage("Specify at least one operation: priceAdjustment, taxGroupId, availableForPurchase, stockAdjustment, addCollectionIds, or removeCollectionIds.");
            return result;
        }

        if (payload.TaxGroupId.HasValue)
        {
            var tg = await taxService.GetTaxGroup(payload.TaxGroupId.Value, ct);
            if (tg == null)
            {
                result.AddErrorMessage($"TaxGroup '{payload.TaxGroupId}' was not found.");
                return result;
            }
        }

        if (payload.PriceAdjustment != null)
        {
            var mode = payload.PriceAdjustment.Mode?.Trim().ToLowerInvariant();
            if (mode is not ("percent" or "fixed" or "set"))
            {
                result.AddErrorMessage("priceAdjustment.mode must be 'percent', 'fixed', or 'set'.");
                return result;
            }

            payload.PriceAdjustment.Mode = mode;
        }

        var (allowedRootIds, allowedWarehouseIds) = await ResolveStoreRestrictionsAsync(ct);

        if (payload.StockAdjustment != null)
        {
            var mode = payload.StockAdjustment.Mode?.Trim().ToLowerInvariant();
            if (payload.StockAdjustment.WarehouseId == Guid.Empty)
            {
                result.AddErrorMessage("stockAdjustment.warehouseId is required.");
                return result;
            }

            if (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(payload.StockAdjustment.WarehouseId))
            {
                result.AddErrorMessage($"Warehouse '{payload.StockAdjustment.WarehouseId}' is not available in the active store.");
                return result;
            }

            if (mode is not ("set" or "delta"))
            {
                result.AddErrorMessage("stockAdjustment.mode must be 'set' or 'delta'.");
                return result;
            }

            if (mode == "set" && payload.StockAdjustment.Quantity < 0)
            {
                result.AddErrorMessage("stockAdjustment.quantity cannot be negative when mode is 'set'.");
                return result;
            }

            if (mode == "delta" && payload.StockAdjustment.Quantity == 0)
            {
                return McpProposalResult.Rejected("stockAdjustment.quantity cannot be 0 when mode is 'delta'.");
            }

            payload.StockAdjustment.Mode = mode;
        }

        var collectionIds = (payload.AddCollectionIds ?? []).Union(payload.RemoveCollectionIds ?? []).ToList();
        if (collectionIds.Count > 0 && collectionService != null)
        {
            // Only manual collections are assigned by hand
            var found = await collectionService.GetCollectionsByIds(collectionIds, ct);
            var manualIds = found.Where(c => c.CollectionType == CollectionType.Manual).Select(c => c.Id).ToHashSet();
            var invalid = collectionIds.Where(id => !manualIds.Contains(id)).Select(id => (Guid?)id).FirstOrDefault();
            if (invalid.HasValue)
            {
                return McpProposalResult.Rejected($"Collection '{invalid}' was not found or adds its products automatically.");
            }
        }

        var variants = await productService.GetVariantsByIds(distinctIds, ct);
        var variantLookup = variants
            .Where(v => allowedRootIds == null || allowedRootIds.Contains(v.ProductRootId))
            .ToDictionary(v => v.Id);

        // The payload has the resulting value of every record, not the instruction, so the reviewer sees and
        // approves each figure. Only a stock delta stays a delta: it is added to the stock at that moment.
        var skipped = new List<string>(args.Ignored);
        var variantChanges = new JsonArray();
        var productChanges = new JsonArray();
        var targetIds = new List<string>();
        var productIds = new HashSet<Guid>();
        foreach (var id in distinctIds)
        {
            if (!variantLookup.TryGetValue(id, out var variant))
            {
                skipped.Add($"Variant '{id:D}' was not found and will be skipped.");
                continue;
            }

            targetIds.Add($"product:{id:D}");
            var variantChange = new JsonObject { ["variantId"] = id.ToString("D") };
            if (payload.PriceAdjustment != null)
            {
                var nextPrice = ComputeNewPrice(variant.Price, payload.PriceAdjustment);
                if (nextPrice < 0m)
                {
                    return McpProposalResult.Rejected($"Price adjustment would make variant {McpProposalText.Quote(variant.Sku)} price negative ({nextPrice:0.00}).");
                }

                variantChange["price"] = nextPrice;
            }

            if (payload.AvailableForPurchase.HasValue)
            {
                variantChange["availableForPurchase"] = payload.AvailableForPurchase.Value;
            }

            if (payload.StockAdjustment is { } stock)
            {
                var stockError = AddStockChange(variantChange, variant, stock);
                if (stockError != null)
                {
                    return McpProposalResult.Rejected(stockError);
                }
            }

            variantChanges.Add(variantChange);
            if (variant.ProductRoot != null && productIds.Add(variant.ProductRootId) &&
                CreateProductChange(variant.ProductRoot, payload) is { } productChange)
            {
                productChanges.Add(productChange);
            }
        }

        if (variantChanges.Count == 0)
        {
            return McpProposalResult.Rejected("None of the specified productIds exist.");
        }

        var payloadJson = McpProposalJson.Serialize(new JsonObject
        {
            ["variants"] = variantChanges,
            ["products"] = productChanges
        });
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var preview = new McpProposalPreview
        {
            Skipped = skipped,
            Warnings = await McpProductWarnings.FindAsync(
                efCoreScopeProvider,
                payload.StockAdjustment != null || payload.AvailableForPurchase == true ? variantLookup.Keys.ToList() : [],
                ct),
            AffectedCount = variantChanges.Count
        };

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = $"Bulk Update {variantChanges.Count} Variant{(variantChanges.Count == 1 ? "" : "s")}",
                Summary = $"Apply staged bulk update to {variantChanges.Count} explicit product variant(s).",
                PayloadJson = payloadJson,
                Preview = preview,
                TargetIds = targetIds,
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct),
                RequiresTypedConfirm = RequiresTypedConfirm,
                ConfirmationPhrase = BuildConfirmationPhrase(preview),
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var change = JsonObject.Create(payload);
        var variantChanges = Items(change, "variants");
        var productChanges = Items(change, "products");
        var variants = (await LoadVariantsAsync(variantChanges, ct)).ToDictionary(v => v.Id);
        var roots = variants.Values
            .Where(v => v.ProductRoot != null)
            .GroupBy(v => v.ProductRootId)
            .ToDictionary(g => g.Key, g => g.First().ProductRoot!);

        var labels = new Dictionary<string, string> { [string.Empty] = "Catalog" };
        var notes = new Dictionary<string, string>();
        var effects = new List<McpProposalChangeItem>();
        var currentVariants = new JsonArray();
        for (var i = 0; i < variantChanges.Count; i++)
        {
            var variantChange = variantChanges[i];
            if (!variants.TryGetValue(ReadId(variantChange, "variantId"), out var variant))
            {
                return null;
            }

            var path = $"variants[{i}]";
            labels[path] = McpVariantChanges.Label(variant);
            var current = McpVariantChanges.Current(variant);
            if (variantChange.ContainsKey("price") || variantChange.ContainsKey("availableForPurchase") ||
                variantChange.ContainsKey("stockUpdates"))
            {
                effects.AddRange(McpVariantChanges.SaleDateEffects(variant, variantChange));
            }

            if (Items(variantChange, "stockUpdates") is [var stockUpdate])
            {
                var warehouseId = ReadId(stockUpdate, "warehouseId");
                labels[$"{path}.stockUpdates[0]"] = McpVariantChanges.StockLabel(variant, warehouseId);
                current["stockUpdates"] = new JsonArray(McpVariantChanges.CurrentStock(variant, warehouseId));
            }

            if (variantChange["stockChange"] is JsonObject stockChange)
            {
                var warehouseId = ReadId(stockChange, "warehouseId");
                var live = variant.ProductWarehouses.FirstOrDefault(pw => pw.WarehouseId == warehouseId)?.Stock ?? 0;
                labels[$"{path}.stockChange"] = McpVariantChanges.StockLabel(variant, warehouseId);
                notes[$"{path}.stockChange.stockAdded"] =
                    $"Added to the stock at the moment of approval. Stock when staged: {live}, which would become {live + stockChange["stockAdded"]!.GetValue<int>()}.";
                current["stockChange"] = new JsonObject { ["warehouseId"] = warehouseId.ToString("D") };
            }

            currentVariants.Add(current);
        }

        effects.AddRange(await ReadDefaultVariantEffectsAsync(roots, variants, variantChanges, ct));

        var currentProducts = new JsonArray();
        for (var i = 0; i < productChanges.Count; i++)
        {
            if (!roots.TryGetValue(ReadId(productChanges[i], "productRootId"), out var root))
            {
                return null;
            }

            labels[$"products[{i}]"] = $"Product: {root.RootName}";
            currentProducts.Add(CurrentProduct(root));
        }

        return new McpProposalState
        {
            Current = new JsonObject { ["variants"] = currentVariants, ["products"] = currentProducts },
            EntityLabels = labels,
            Notes = notes,
            Effects = effects
        };
    }

    private async Task<List<McpProposalChangeItem>> ReadDefaultVariantEffectsAsync(
        IReadOnlyDictionary<Guid, ProductRoot> roots,
        IReadOnlyDictionary<Guid, Product> changedVariants,
        IReadOnlyList<JsonObject> variantChanges,
        CancellationToken ct)
    {
        var effects = new List<McpProposalChangeItem>();
        if (!variantChanges.Any(c => c.ContainsKey("availableForPurchase") || c.ContainsKey("stockUpdates") || c.ContainsKey("stockChange")))
        {
            return effects;
        }

        foreach (var root in roots.Values)
        {
            var withVariants = await productService.GetProductRoot(root.Id, includeProducts: true, cancellationToken: ct);
            var variants = await productService.GetVariantsByIds(withVariants?.Products.Select(p => p.Id) ?? [], ct);
            effects.AddRange(McpDefaultVariantForecast.Effects(
                variants,
                root.ProductRootWarehouses.Select(w => w.WarehouseId).ToHashSet(),
                variantChanges.Where(c => changedVariants[ReadId(c, "variantId")].ProductRootId == root.Id)));
        }

        return effects;
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        var variants = await LoadVariantsAsync(Items(JsonObject.Create(payload), "variants"), ct);
        var canonical = JsonSerializer.Serialize(
            variants.OrderBy(v => v.Id).Select(v => new
            {
                v.Id,
                v.Price,
                v.AvailableForPurchase,
                v.DateUpdated,
                TaxGroupId = v.ProductRoot?.TaxGroupId
            }).ToList());

        return McpCryptoHelper.ComputeSha256Hex(canonical);
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var change = JsonNode.Parse(proposal.PayloadJson ?? "{}")!.AsObject();
        var variantChanges = Items(change, "variants");
        if (variantChanges.Count is 0 or > MaxVariantsPerBulkProposal)
        {
            return McpProposalResult.NotApplied("Invalid bulk catalog update payload.");
        }

        var (allowedRootIds, allowedWarehouseIds) = await ResolveStoreRestrictionsAsync(ct);
        var warehouseIds = variantChanges
            .SelectMany(v => Items(v, "stockUpdates").Append(v["stockChange"] as JsonObject))
            .OfType<JsonObject>()
            .Select(s => ReadId(s, "warehouseId"));
        if (allowedWarehouseIds != null && warehouseIds.Any(id => !allowedWarehouseIds.Contains(id)))
        {
            return McpProposalResult.NotApplied("The stock warehouse is not available in the active store.");
        }

        var variants = (await LoadVariantsAsync(variantChanges, ct)).ToDictionary(v => v.Id);
        if (variants.Count != variantChanges.Count ||
            (allowedRootIds != null && variants.Values.Any(v => !allowedRootIds.Contains(v.ProductRootId))))
        {
            return McpProposalResult.NotApplied("One or more target variants are not assigned to the active store.");
        }

        var checkedState = context.CheckedState?.Current;
        var progress = context.Progress;
        // First the products: a new price or stock can change their automated collections
        var productChanges = Items(change, "products");
        var names = variants.Values
            .Where(v => v.ProductRoot != null)
            .DistinctBy(v => v.ProductRootId)
            .ToDictionary(v => v.ProductRootId, v => v.ProductRoot.RootName);
        for (var i = 0; i < productChanges.Count; i++)
        {
            var productChange = productChanges[i];
            var checkedValues = McpProposalSaveGuard.Item(checkedState, "products", i);
            var productRootId = ReadId(productChange, "productRootId");
            progress.AddStep(
                $"product {McpProposalText.Quote(names.GetValueOrDefault(productRootId) ?? productRootId.ToString("D"))}",
                "Failed to update product.",
                () =>
                {
                    var update = McpProposalJson.Read<UpdateProductRootDto>(productChange);
                    update.CheckBeforeSave = now => McpProposalSaveGuard.FindChange(checkedValues, CurrentProduct(now), productChange.Select(p => p.Key));
                    return productService.UpdateProductRoot(productRootId, update, ct);
                });
        }

        for (var i = 0; i < variantChanges.Count; i++)
        {
            var variantChange = variantChanges[i];
            var checkedValues = McpProposalSaveGuard.Item(checkedState, "variants", i);
            var variant = variants[ReadId(variantChange, "variantId")];
            if (variantChange.ContainsKey("price") || variantChange.ContainsKey("availableForPurchase") ||
                variantChange.ContainsKey("stockUpdates"))
            {
                progress.AddStep(
                    McpProposalText.Quote(McpVariantChanges.Label(variant)),
                    "Failed to update variant.",
                    () => productService.UpdateVariant(variant.ProductRootId, variant.Id, McpVariantChanges.ToUpdate(variantChange, checkedValues), ct));
            }

            if (variantChange["stockChange"] is JsonObject stockChange)
            {
                if (warehouseService == null)
                {
                    return McpProposalResult.NotApplied("Stock adjustments are not available.");
                }

                // Adds to the live figure inside the stock lock, so sales since the preview are kept
                progress.AddStep(
                    $"stock of {McpProposalText.Quote(McpVariantChanges.Label(variant))}",
                    "Failed to adjust stock.",
                    () => warehouseService.AdjustStock(new StockAdjustmentParameters
                    {
                        ProductId = variant.Id,
                        WarehouseId = ReadId(stockChange, "warehouseId"),
                        Adjustment = stockChange["stockAdded"]!.GetValue<int>(),
                        Reason = "AI bulk catalog update",
                        ActorName = context.UserName
                    }, ct));
            }
        }

        return await progress.RunStepsAsync() ?? McpProposalResult.Applied(new
        {
            applied = true,
            updatedVariantCount = variantChanges.Count,
            updatedRootCount = productChanges.Count
        });
    }

    private static string? AddStockChange(JsonObject variantChange, Product variant, StockAdjustmentItem adjustment)
    {
        var stock = variant.ProductWarehouses.FirstOrDefault(pw => pw.WarehouseId == adjustment.WarehouseId);
        if (adjustment.Mode == "delta")
        {
            if (stock == null)
            {
                return $"Variant {McpProposalText.Quote(variant.Sku)} has no stock record at warehouse '{adjustment.WarehouseId}'. Use mode 'set' to create one.";
            }

            if (stock.Stock + adjustment.Quantity < 0)
            {
                return $"Stock adjustment would make variant {McpProposalText.Quote(variant.Sku)} stock negative ({stock.Stock + adjustment.Quantity}).";
            }

            variantChange["stockChange"] = new JsonObject
            {
                ["warehouseId"] = adjustment.WarehouseId.ToString("D"),
                ["stockAdded"] = adjustment.Quantity
            };
            return null;
        }

        var change = new JsonObject
        {
            ["warehouseId"] = adjustment.WarehouseId.ToString("D"),
            ["stock"] = adjustment.Quantity
        };
        McpVariantChanges.CompleteStockChange(change, variant, adjustment.WarehouseId);
        variantChange["stockUpdates"] = new JsonArray(change);
        return null;
    }

    private static JsonObject CurrentProduct(ProductRoot root) => new()
    {
        ["productRootId"] = root.Id.ToString("D"),
        ["taxGroupId"] = root.TaxGroupId.ToString("D"),
        ["collectionIds"] = ToJson(root.Collections.Select(c => c.Id).Order())
    };

    private static JsonObject? CreateProductChange(ProductRoot root, BulkCatalogArguments arguments)
    {
        var change = new JsonObject { ["productRootId"] = root.Id.ToString("D") };
        if (arguments.TaxGroupId.HasValue)
        {
            change["taxGroupId"] = arguments.TaxGroupId.Value.ToString("D");
        }

        if (arguments.AddCollectionIds is { Count: > 0 } || arguments.RemoveCollectionIds is { Count: > 0 })
        {
            var removed = arguments.RemoveCollectionIds ?? [];
            var collectionIds = root.Collections
                .Where(c => c.CollectionType != CollectionType.Manual || !removed.Contains(c.Id))
                .Select(c => c.Id)
                .Union((arguments.AddCollectionIds ?? []).Except(removed));
            change["collectionIds"] = ToJson(collectionIds.Order());
        }

        return change.Count > 1 ? change : null;
    }

    private async Task<List<Product>> LoadVariantsAsync(IReadOnlyList<JsonObject> variantChanges, CancellationToken ct) =>
        await productService.GetVariantsByIds(variantChanges.Select(v => ReadId(v, "variantId")), ct);

    private static List<JsonObject> Items(JsonObject? source, string name) =>
        (source?[name] as JsonArray ?? []).OfType<JsonObject>().ToList();

    private static Guid ReadId(JsonObject source, string name) =>
        Guid.TryParse(source[name]?.ToString(), out var id) ? id : Guid.Empty;

    private static JsonArray ToJson(IEnumerable<Guid> ids) =>
        new(ids.Order().Select(id => (JsonNode?)JsonValue.Create(id.ToString("D"))).ToArray());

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

    private static decimal ComputeNewPrice(decimal currentPrice, PriceAdjustmentItem adj) =>
        adj.Mode switch
        {
            "percent" => Math.Round(currentPrice * (1m + (adj.Value / 100m)), 2, MidpointRounding.AwayFromZero),
            "fixed" => Math.Round(currentPrice + adj.Value, 2, MidpointRounding.AwayFromZero),
            "set" => Math.Round(adj.Value, 2, MidpointRounding.AwayFromZero),
            _ => currentPrice
        };

    private sealed class BulkCatalogArguments
    {
        public List<Guid> ProductIds { get; set; } = [];
        public PriceAdjustmentItem? PriceAdjustment { get; set; }
        public Guid? TaxGroupId { get; set; }
        public bool? AvailableForPurchase { get; set; }
        public List<Guid>? AddCollectionIds { get; set; }
        public List<Guid>? RemoveCollectionIds { get; set; }
        public StockAdjustmentItem? StockAdjustment { get; set; }
    }

    private sealed class PriceAdjustmentItem
    {
        public string Mode { get; set; } = "percent";
        public decimal Value { get; set; }
    }

    private sealed class StockAdjustmentItem
    {
        public Guid WarehouseId { get; set; }
        public string Mode { get; set; } = "set";
        public int Quantity { get; set; }
    }
}
