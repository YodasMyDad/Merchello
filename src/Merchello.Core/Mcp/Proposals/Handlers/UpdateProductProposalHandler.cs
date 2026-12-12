using System.Text.Json;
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

public class UpdateProductProposalHandler(
    IProductService productService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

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
        var result = new CrudResult<McpStagedProposalData>();
        UpdateProductPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<UpdateProductPayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid update product arguments: {ex.Message}");
            return result;
        }

        if (payload == null || payload.ProductRootId == Guid.Empty)
        {
            result.AddErrorMessage("productRootId is required.");
            return result;
        }

        var (allowedRootIds, allowedWarehouseIds) = await ResolveStoreRestrictionsAsync(ct);
        if (allowedRootIds != null && !allowedRootIds.Contains(payload.ProductRootId))
        {
            result.AddErrorMessage($"ProductRoot '{payload.ProductRootId}' was not found.");
            return result;
        }

        if (allowedWarehouseIds != null)
        {
            if (payload.RootUpdates?.WarehouseIds != null)
            {
                foreach (var warehouseId in payload.RootUpdates.WarehouseIds)
                {
                    if (!allowedWarehouseIds.Contains(warehouseId))
                    {
                        result.AddErrorMessage($"Warehouse '{warehouseId}' is not available in the active store.");
                        return result;
                    }
                }
            }

            foreach (var vu in payload.VariantUpdates)
            {
                if (vu.StockUpdates is { Count: > 0 })
                {
                    foreach (var su in vu.StockUpdates)
                    {
                        if (!allowedWarehouseIds.Contains(su.WarehouseId))
                        {
                            result.AddErrorMessage($"Warehouse '{su.WarehouseId}' is not available in the active store.");
                            return result;
                        }
                    }
                }
            }
        }

        var root = await productService.GetProductRoot(payload.ProductRootId, includeProducts: true, includeWarehouses: true, ct);
        if (root == null)
        {
            result.AddErrorMessage($"ProductRoot '{payload.ProductRootId}' was not found.");
            return result;
        }

        var changes = new List<McpProposalChangeItem>();
        var targetIds = new List<string> { $"productRoot:{root.Id:D}" };

        if (payload.RootUpdates != null)
        {
            var r = payload.RootUpdates;
            if (!string.IsNullOrWhiteSpace(r.RootName) && !string.Equals(root.RootName, r.RootName.Trim(), StringComparison.Ordinal))
            {
                changes.Add(new McpProposalChangeItem { Entity = "ProductRoot", Field = "RootName", Operation = "update", OldValue = root.RootName, NewValue = r.RootName.Trim() });
            }

            if (r.Description != null && !string.Equals(root.Description, r.Description, StringComparison.Ordinal))
            {
                changes.Add(new McpProposalChangeItem { Entity = "ProductRoot", Field = "Description", Operation = "update", OldValue = Truncate(root.Description), NewValue = Truncate(r.Description) });
            }

            if (r.PageTitle != null && !string.Equals(root.PageTitle, r.PageTitle, StringComparison.Ordinal))
            {
                changes.Add(new McpProposalChangeItem { Entity = "ProductRoot", Field = "PageTitle", Operation = "update", OldValue = root.PageTitle, NewValue = r.PageTitle });
            }

            if (r.MetaDescription != null && !string.Equals(root.MetaDescription, r.MetaDescription, StringComparison.Ordinal))
            {
                changes.Add(new McpProposalChangeItem { Entity = "ProductRoot", Field = "MetaDescription", Operation = "update", OldValue = root.MetaDescription, NewValue = r.MetaDescription });
            }

            if (r.TaxGroupId.HasValue && r.TaxGroupId.Value != root.TaxGroupId)
            {
                changes.Add(new McpProposalChangeItem { Entity = "ProductRoot", Field = "TaxGroupId", Operation = "update", OldValue = root.TaxGroupId.ToString("D"), NewValue = r.TaxGroupId.Value.ToString("D") });
            }

            if (r.ProductTypeId.HasValue && r.ProductTypeId.Value != root.ProductTypeId)
            {
                changes.Add(new McpProposalChangeItem { Entity = "ProductRoot", Field = "ProductTypeId", Operation = "update", OldValue = root.ProductTypeId.ToString("D"), NewValue = r.ProductTypeId.Value.ToString("D") });
            }

            if (r.CollectionIds != null)
            {
                changes.Add(new McpProposalChangeItem { Entity = "ProductRoot", Field = "CollectionIds", Operation = "update", NewValue = $"{r.CollectionIds.Count} collection(s)" });
            }

            if (r.WarehouseIds != null)
            {
                changes.Add(new McpProposalChangeItem { Entity = "ProductRoot", Field = "WarehouseIds", Operation = "update", NewValue = $"{r.WarehouseIds.Count} warehouse(s)" });
            }
        }

        foreach (var vu in payload.VariantUpdates)
        {
            var variant = root.Products.FirstOrDefault(p => p.Id == vu.VariantId);
            if (variant == null)
            {
                result.AddErrorMessage($"Variant '{vu.VariantId}' does not belong to ProductRoot '{root.Id}'.");
                return result;
            }

            if (vu.Price.HasValue && vu.Price.Value < 0m)
            {
                result.AddErrorMessage($"Variant '{variant.Sku}' price cannot be negative.");
                return result;
            }

            targetIds.Add($"product:{variant.Id:D}");

            if (vu.Price.HasValue && vu.Price.Value != variant.Price)
            {
                changes.Add(new McpProposalChangeItem { Entity = $"Variant:{variant.Sku}", Field = "Price", Operation = "update", OldValue = variant.Price.ToString("0.00"), NewValue = vu.Price.Value.ToString("0.00") });
            }

            if (vu.CostOfGoods.HasValue && vu.CostOfGoods.Value != variant.CostOfGoods)
            {
                changes.Add(new McpProposalChangeItem { Entity = $"Variant:{variant.Sku}", Field = "CostOfGoods", Operation = "update", OldValue = variant.CostOfGoods.ToString("0.00"), NewValue = vu.CostOfGoods.Value.ToString("0.00") });
            }

            if (!string.IsNullOrWhiteSpace(vu.Name) && !string.Equals(vu.Name.Trim(), variant.Name, StringComparison.Ordinal))
            {
                changes.Add(new McpProposalChangeItem { Entity = $"Variant:{variant.Sku}", Field = "Name", Operation = "update", OldValue = variant.Name, NewValue = vu.Name.Trim() });
            }

            if (vu.AvailableForPurchase.HasValue && vu.AvailableForPurchase.Value != variant.AvailableForPurchase)
            {
                changes.Add(new McpProposalChangeItem { Entity = $"Variant:{variant.Sku}", Field = "AvailableForPurchase", Operation = "update", OldValue = variant.AvailableForPurchase.ToString(), NewValue = vu.AvailableForPurchase.Value.ToString() });
            }

            if (vu.OnSale.HasValue && vu.OnSale.Value != variant.OnSale)
            {
                changes.Add(new McpProposalChangeItem { Entity = $"Variant:{variant.Sku}", Field = "OnSale", Operation = "update", OldValue = variant.OnSale.ToString(), NewValue = vu.OnSale.Value.ToString() });
            }

            if (vu.StockUpdates is { Count: > 0 })
            {
                foreach (var su in vu.StockUpdates)
                {
                    if (su.Stock < 0)
                    {
                        result.AddErrorMessage($"Variant '{variant.Sku}' stock cannot be negative.");
                        return result;
                    }

                    changes.Add(new McpProposalChangeItem { Entity = $"Variant:{variant.Sku}", Field = $"Stock[{su.WarehouseId:D}]", Operation = "update", NewValue = $"{su.Stock} (Track={su.TrackStock})" });
                }
            }
        }

        if (changes.Count == 0)
        {
            result.AddErrorMessage("No product changes were detected.");
            return result;
        }

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        var preview = new McpProposalPreview
        {
            Changes = changes,
            AffectedCount = Math.Max(1, payload.VariantUpdates.Count > 0 ? payload.VariantUpdates.Count : 1)
        };

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Update Product: {root.RootName}",
            Summary = $"Apply {changes.Count} update(s) to product '{root.RootName}'.",
            PayloadJson = payloadJson,
            Preview = preview,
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

        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snapshot, JsonOptions));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<UpdateProductPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid update product payload.");
            return result;
        }

        var (allowedRootIds, allowedWarehouseIds) = await ResolveStoreRestrictionsAsync(ct);
        if (allowedRootIds != null && !allowedRootIds.Contains(payload.ProductRootId))
        {
            result.AddErrorMessage($"ProductRoot '{payload.ProductRootId}' was not found.");
            return result;
        }

        if (allowedWarehouseIds != null)
        {
            if (payload.RootUpdates?.WarehouseIds != null &&
                payload.RootUpdates.WarehouseIds.Any(wid => !allowedWarehouseIds.Contains(wid)))
            {
                result.AddErrorMessage("One or more specified warehouses are not available in the active store.");
                return result;
            }

            foreach (var vu in payload.VariantUpdates)
            {
                if (vu.StockUpdates is { Count: > 0 } &&
                    vu.StockUpdates.Any(su => !allowedWarehouseIds.Contains(su.WarehouseId)))
                {
                    result.AddErrorMessage("One or more specified stock warehouses are not available in the active store.");
                    return result;
                }
            }
        }

        if (payload.RootUpdates != null)
        {
            var updRoot = await productService.UpdateProductRoot(payload.ProductRootId, payload.RootUpdates, ct);
            if (!updRoot.Success)
            {
                foreach (var msg in updRoot.Messages)
                {
                    result.Messages.Add(msg);
                }

                return result;
            }
        }

        var updatedVariants = 0;
        foreach (var vu in payload.VariantUpdates)
        {
            var updVar = await productService.UpdateVariant(payload.ProductRootId, vu.VariantId, new UpdateVariantDto
            {
                Name = vu.Name,
                Sku = vu.Sku,
                Gtin = vu.Gtin,
                Price = vu.Price,
                CostOfGoods = vu.CostOfGoods,
                OnSale = vu.OnSale,
                PreviousPrice = vu.PreviousPrice,
                AvailableForPurchase = vu.AvailableForPurchase,
                CanPurchase = vu.CanPurchase,
                HsCode = vu.HsCode
            }, ct);
            if (!updVar.Success)
            {
                foreach (var msg in updVar.Messages)
                {
                    result.Messages.Add(msg);
                }

                return result;
            }

            if (vu.StockUpdates is { Count: > 0 })
            {
                foreach (var su in vu.StockUpdates)
                {
                    var st = await productService.UpdateVariantStock(new UpdateVariantStockParameters
                    {
                        VariantId = vu.VariantId,
                        WarehouseId = su.WarehouseId,
                        Stock = su.Stock,
                        ReorderPoint = su.ReorderPoint,
                        TrackStock = su.TrackStock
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
            }

            updatedVariants++;
        }

        result.ResultObject = new
        {
            applied = true,
            productRootId = payload.ProductRootId,
            updatedVariants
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

    private static string? Truncate(string? value) =>
        value == null ? null : (value.Length <= 80 ? value : value[..80] + "...");

    private sealed class UpdateProductPayload
    {
        public Guid ProductRootId { get; set; }
        public UpdateProductRootDto? RootUpdates { get; set; }
        public List<VariantUpdateItem> VariantUpdates { get; set; } = [];
    }

    private sealed class VariantUpdateItem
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
        public List<StockUpdateItem>? StockUpdates { get; set; }
    }

    private sealed class StockUpdateItem
    {
        public Guid WarehouseId { get; set; }
        public int Stock { get; set; }
        public int? ReorderPoint { get; set; }
        public bool TrackStock { get; set; } = true;
    }
}
