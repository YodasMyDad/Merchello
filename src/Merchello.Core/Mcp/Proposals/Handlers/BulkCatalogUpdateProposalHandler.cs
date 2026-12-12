using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class BulkCatalogUpdateProposalHandler(
    IProductService productService,
    ITaxService taxService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpProposalHandler
{
    public const int MaxVariantsPerBulkProposal = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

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

        BulkCatalogPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<BulkCatalogPayload>(arguments.GetRawText(), JsonOptions);
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid bulk catalog update arguments: {ex.Message}");
            return result;
        }

        if (payload == null)
        {
            result.AddErrorMessage("Invalid bulk catalog update payload.");
            return result;
        }

        payload.ProductIds = distinctIds;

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

            payload.StockAdjustment.Mode = mode;
        }

        var variants = await productService.GetVariantsByIds(distinctIds, ct);
        var variantLookup = variants
            .Where(v => allowedRootIds == null || allowedRootIds.Contains(v.ProductRootId))
            .ToDictionary(v => v.Id);

        var changes = new List<McpProposalChangeItem>();
        var skipped = new List<string>();
        var validTargetVariantIds = new List<Guid>();

        foreach (var id in distinctIds)
        {
            if (!variantLookup.TryGetValue(id, out var variant))
            {
                skipped.Add($"Variant '{id:D}' was not found and will be skipped.");
                continue;
            }

            validTargetVariantIds.Add(id);

            if (payload.PriceAdjustment != null)
            {
                var nextPrice = ComputeNewPrice(variant.Price, payload.PriceAdjustment);
                if (nextPrice < 0m)
                {
                    result.AddErrorMessage($"Price adjustment would make variant '{variant.Sku}' price negative ({nextPrice:0.00}).");
                    return result;
                }

                changes.Add(new McpProposalChangeItem
                {
                    Entity = $"Variant:{variant.Sku}",
                    Field = "Price",
                    Operation = "update",
                    OldValue = variant.Price.ToString("0.00"),
                    NewValue = nextPrice.ToString("0.00")
                });
            }

            if (payload.AvailableForPurchase.HasValue)
            {
                changes.Add(new McpProposalChangeItem
                {
                    Entity = $"Variant:{variant.Sku}",
                    Field = "AvailableForPurchase",
                    Operation = "update",
                    OldValue = variant.AvailableForPurchase.ToString(),
                    NewValue = payload.AvailableForPurchase.Value.ToString()
                });
            }

            if (payload.TaxGroupId.HasValue)
            {
                changes.Add(new McpProposalChangeItem
                {
                    Entity = $"ProductRoot:{variant.ProductRootId:D}",
                    Field = "TaxGroupId",
                    Operation = "update",
                    OldValue = variant.ProductRoot?.TaxGroupId.ToString("D"),
                    NewValue = payload.TaxGroupId.Value.ToString("D")
                });
            }

            if (payload.StockAdjustment != null)
            {
                changes.Add(new McpProposalChangeItem
                {
                    Entity = $"Variant:{variant.Sku}",
                    Field = $"Stock[{payload.StockAdjustment.WarehouseId:D}]",
                    Operation = "update",
                    NewValue = $"{payload.StockAdjustment.Mode} {payload.StockAdjustment.Quantity}"
                });
            }
        }

        if (validTargetVariantIds.Count == 0)
        {
            result.AddErrorMessage("None of the specified productIds exist.");
            return result;
        }

        payload.ProductIds = validTargetVariantIds;
        var targetIds = validTargetVariantIds.Select(id => $"product:{id:D}").ToList();
        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        var preview = new McpProposalPreview
        {
            Changes = changes,
            Skipped = skipped,
            AffectedCount = validTargetVariantIds.Count
        };

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Bulk Update {validTargetVariantIds.Count} Variant{(validTargetVariantIds.Count == 1 ? "" : "s")}",
            Summary = $"Apply staged bulk update to {validTargetVariantIds.Count} explicit product variant(s).",
            PayloadJson = payloadJson,
            Preview = preview,
            TargetIds = targetIds,
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = RequiresTypedConfirm,
            ConfirmationPhrase = BuildConfirmationPhrase(preview),
            RequiredPermissions = RequiredPermissions
        };

        return result;
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        var ids = new List<Guid>();
        if (payload.TryGetProperty("productIds", out var el) && el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && Guid.TryParse(item.GetString(), out var g))
                {
                    ids.Add(g);
                }
            }
        }

        var variants = await productService.GetVariantsByIds(ids, ct);
        var canonical = JsonSerializer.Serialize(
            variants.OrderBy(v => v.Id).Select(v => new
            {
                v.Id,
                v.Price,
                v.AvailableForPurchase,
                v.DateUpdated,
                TaxGroupId = v.ProductRoot?.TaxGroupId
            }).ToList(),
            JsonOptions);

        return McpCryptoHelper.ComputeSha256Hex(canonical);
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<BulkCatalogPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null || payload.ProductIds.Count == 0 || payload.ProductIds.Count > MaxVariantsPerBulkProposal)
        {
            result.AddErrorMessage("Invalid bulk catalog update payload.");
            return result;
        }

        var (allowedRootIds, allowedWarehouseIds) = await ResolveStoreRestrictionsAsync(ct);
        if (payload.StockAdjustment != null &&
            allowedWarehouseIds != null &&
            !allowedWarehouseIds.Contains(payload.StockAdjustment.WarehouseId))
        {
            result.AddErrorMessage($"Warehouse '{payload.StockAdjustment.WarehouseId}' is not available in the active store.");
            return result;
        }

        var variants = await productService.GetVariantsByIds(payload.ProductIds, ct);
        if (allowedRootIds != null && variants.Any(v => !allowedRootIds.Contains(v.ProductRootId)))
        {
            result.AddErrorMessage("One or more target variants are not assigned to the active store.");
            return result;
        }
        var updatedRootIds = new HashSet<Guid>();
        var updatedVariantCount = 0;

        foreach (var variant in variants)
        {
            if (payload.PriceAdjustment != null || payload.AvailableForPurchase.HasValue)
            {
                var nextPrice = payload.PriceAdjustment != null
                    ? ComputeNewPrice(variant.Price, payload.PriceAdjustment)
                    : (decimal?)null;
                if (nextPrice.HasValue && nextPrice.Value < 0m)
                {
                    result.AddErrorMessage($"Computed price for '{variant.Sku}' was negative.");
                    return result;
                }

                var upd = await productService.UpdateVariant(variant.ProductRootId, variant.Id, new UpdateVariantDto
                {
                    Price = nextPrice,
                    AvailableForPurchase = payload.AvailableForPurchase
                }, ct);
                if (!upd.Success)
                {
                    foreach (var msg in upd.Messages)
                    {
                        result.Messages.Add(msg);
                    }

                    return result;
                }
            }

            if (payload.StockAdjustment != null)
            {
                var currentStock = variant.ProductWarehouses
                    .FirstOrDefault(pw => pw.WarehouseId == payload.StockAdjustment.WarehouseId)?.Stock ?? 0;
                var nextStock = payload.StockAdjustment.Mode == "delta"
                    ? Math.Max(0, currentStock + payload.StockAdjustment.Quantity)
                    : Math.Max(0, payload.StockAdjustment.Quantity);

                var st = await productService.UpdateVariantStock(new UpdateVariantStockParameters
                {
                    VariantId = variant.Id,
                    WarehouseId = payload.StockAdjustment.WarehouseId,
                    Stock = nextStock,
                    TrackStock = true
                }, ct);
                if (!st.Success)
                {
                    foreach (var msg in st.Messages)
                    {
                        result.Messages.Add(msg);
                    }

                    return result;
                }
            }

            if ((payload.TaxGroupId.HasValue ||
                 payload.AddCollectionIds is { Count: > 0 } ||
                 payload.RemoveCollectionIds is { Count: > 0 }) &&
                updatedRootIds.Add(variant.ProductRootId))
            {
                var rootDetail = await productService.GetProductRootWithDetails(variant.ProductRootId, ct);
                List<Guid>? nextCollections = null;
                if (payload.AddCollectionIds is { Count: > 0 } || payload.RemoveCollectionIds is { Count: > 0 })
                {
                    var currentCols = new HashSet<Guid>(rootDetail?.CollectionIds ?? []);
                    if (payload.AddCollectionIds != null)
                    {
                        foreach (var c in payload.AddCollectionIds) currentCols.Add(c);
                    }

                    if (payload.RemoveCollectionIds != null)
                    {
                        foreach (var c in payload.RemoveCollectionIds) currentCols.Remove(c);
                    }

                    nextCollections = currentCols.ToList();
                }

                var rUpd = await productService.UpdateProductRoot(variant.ProductRootId, new UpdateProductRootDto
                {
                    TaxGroupId = payload.TaxGroupId,
                    CollectionIds = nextCollections
                }, ct);
                if (!rUpd.Success)
                {
                    foreach (var msg in rUpd.Messages)
                    {
                        result.Messages.Add(msg);
                    }

                    return result;
                }
            }

            updatedVariantCount++;
        }

        result.ResultObject = new
        {
            applied = true,
            updatedVariantCount,
            updatedRootCount = updatedRootIds.Count
        };
        return result;
    }

    private async Task<(IReadOnlySet<Guid>? AllowedProductRootIds, IReadOnlySet<Guid>? AllowedWarehouseIds)> ResolveStoreRestrictionsAsync(
        CancellationToken ct)
    {
        if (storeContext == null ||
            multiStoreService == null ||
            storeContext.IsAllStoresScope ||
            storeContext.CurrentStoreId == Guid.Empty)
        {
            return (null, null);
        }

        var allowedRoots = await multiStoreService.GetAllowedProductRootIdsAsync(storeContext.CurrentStoreId, ct);
        var allowedWarehouses = await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, ct);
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

    private sealed class BulkCatalogPayload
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
