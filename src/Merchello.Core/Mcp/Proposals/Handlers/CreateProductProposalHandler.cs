using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Services.Interfaces;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class CreateProductProposalHandler(
    IProductService productService,
    ITaxService taxService,
    IProductTypeService productTypeService,
    IWarehouseService warehouseService) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public McpActionKind ActionKind => McpActionKind.CreateProduct;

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
        CreateProductPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<CreateProductPayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid create product arguments: {ex.Message}");
            return result;
        }

        if (payload == null)
        {
            result.AddErrorMessage("Product arguments are required.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(payload.RootName))
        {
            result.AddErrorMessage("rootName is required.");
            return result;
        }

        payload.RootName = payload.RootName.Trim();
        if (payload.Price < 0m)
        {
            result.AddErrorMessage("price cannot be negative.");
            return result;
        }

        // Digital product invariant: no variant options (IsVariant = false add-ons only)
        if (payload.IsDigitalProduct && payload.Options?.Any(o => o.IsVariant) == true)
        {
            result.AddErrorMessage("Digital products cannot have variant options (isVariant=true). Only non-variant add-ons (isVariant=false) are allowed.");
            return result;
        }

        var taxGroups = await taxService.GetTaxGroups(ct);
        Guid resolvedTaxGroupId;
        if (payload.TaxGroupId.HasValue)
        {
            if (taxGroups.All(t => t.Id != payload.TaxGroupId.Value))
            {
                result.AddErrorMessage($"TaxGroup '{payload.TaxGroupId}' was not found.");
                return result;
            }

            resolvedTaxGroupId = payload.TaxGroupId.Value;
        }
        else if (!string.IsNullOrWhiteSpace(payload.TaxGroupName))
        {
            var match = taxGroups.FirstOrDefault(t => string.Equals(t.Name, payload.TaxGroupName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                result.AddErrorMessage($"TaxGroup named '{payload.TaxGroupName}' was not found.");
                return result;
            }

            resolvedTaxGroupId = match.Id;
        }
        else
        {
            var first = taxGroups.FirstOrDefault();
            if (first == null)
            {
                result.AddErrorMessage("No tax groups exist in the store. Configure tax first using stage_tax_setup or stage_store_setup.");
                return result;
            }

            resolvedTaxGroupId = first.Id;
        }

        var productTypes = await productTypeService.GetProductTypes(ct);
        Guid resolvedProductTypeId;
        if (payload.ProductTypeId.HasValue)
        {
            if (productTypes.All(t => t.Id != payload.ProductTypeId.Value))
            {
                result.AddErrorMessage($"ProductType '{payload.ProductTypeId}' was not found.");
                return result;
            }

            resolvedProductTypeId = payload.ProductTypeId.Value;
        }
        else if (!string.IsNullOrWhiteSpace(payload.ProductTypeName))
        {
            var match = productTypes.FirstOrDefault(t => string.Equals(t.Name, payload.ProductTypeName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                result.AddErrorMessage($"ProductType named '{payload.ProductTypeName}' was not found.");
                return result;
            }

            resolvedProductTypeId = match.Id;
        }
        else
        {
            var first = productTypes.FirstOrDefault();
            if (first == null)
            {
                result.AddErrorMessage("No product types exist in the store. Create one via stage_manage_product_type first.");
                return result;
            }

            resolvedProductTypeId = first.Id;
        }

        var resolvedWarehouseIds = payload.WarehouseIds?.Where(id => id != Guid.Empty).Distinct().ToList() ?? [];
        if (!payload.IsDigitalProduct && resolvedWarehouseIds.Count == 0)
        {
            var warehouses = await warehouseService.GetWarehouses(ct);
            var firstWh = warehouses.FirstOrDefault();
            if (firstWh != null)
            {
                resolvedWarehouseIds.Add(firstWh.Id);
            }
        }

        payload.TaxGroupId = resolvedTaxGroupId;
        payload.ProductTypeId = resolvedProductTypeId;
        payload.WarehouseIds = resolvedWarehouseIds;

        var changes = new List<McpProposalChangeItem>
        {
            new()
            {
                Entity = "ProductRoot",
                Field = payload.RootName,
                Operation = "create",
                NewValue = $"SKU={payload.Sku ?? "(auto)"}, Price={payload.Price:0.00}, Digital={payload.IsDigitalProduct}, Warehouses={resolvedWarehouseIds.Count}"
            }
        };

        if (payload.Options is { Count: > 0 })
        {
            foreach (var opt in payload.Options)
            {
                changes.Add(new McpProposalChangeItem
                {
                    Entity = "ProductOption",
                    Field = opt.Name,
                    Operation = "create",
                    NewValue = $"{(opt.IsVariant ? "Variant" : "Add-on")} ({opt.Values.Count} value(s))"
                });
            }
        }

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, [], ct);

        var preview = new McpProposalPreview
        {
            Changes = changes,
            AffectedCount = 1
        };

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Create Product: {payload.RootName}",
            Summary = $"Create product '{payload.RootName}' (SKU: {payload.Sku ?? "auto"}, Price: {payload.Price:0.00}).",
            PayloadJson = payloadJson,
            Preview = preview,
            TargetIds = [],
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
        var taxGroupId = payload.TryGetProperty("taxGroupId", out var tg) && Guid.TryParse(tg.GetString(), out var tgid) ? tgid : Guid.Empty;
        var productTypeId = payload.TryGetProperty("productTypeId", out var pt) && Guid.TryParse(pt.GetString(), out var ptid) ? ptid : Guid.Empty;
        var hasTaxGroup = await taxService.GetTaxGroup(taxGroupId, ct) != null;
        var types = await productTypeService.GetProductTypes(ct);
        var hasType = types.Any(t => t.Id == productTypeId);

        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(new { taxGroupId, hasTaxGroup, productTypeId, hasType }, JsonOptions));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<CreateProductPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null || !payload.TaxGroupId.HasValue || !payload.ProductTypeId.HasValue)
        {
            result.AddErrorMessage("Invalid create product payload.");
            return result;
        }

        var createDto = new CreateProductRootDto
        {
            RootName = payload.RootName,
            TaxGroupId = payload.TaxGroupId.Value,
            ProductTypeId = payload.ProductTypeId.Value,
            CollectionIds = payload.CollectionIds,
            WarehouseIds = payload.WarehouseIds,
            IsDigitalProduct = payload.IsDigitalProduct,
            DigitalDeliveryMethod = payload.DigitalDeliveryMethod,
            DownloadLinkExpiryDays = payload.DownloadLinkExpiryDays,
            MaxDownloadsPerLink = payload.MaxDownloadsPerLink,
            ShoppingFeedBrand = payload.ShoppingFeedBrand,
            GoogleShoppingFeedCategory = payload.GoogleShoppingFeedCategory,
            DefaultVariant = new CreateVariantDto
            {
                Name = payload.VariantName ?? payload.RootName,
                Sku = payload.Sku,
                Gtin = payload.Gtin,
                Price = payload.Price,
                CostOfGoods = payload.CostOfGoods,
                AvailableForPurchase = payload.AvailableForPurchase,
                CanPurchase = payload.CanPurchase,
                TrackStock = payload.TrackStock,
                InitialStock = payload.InitialStock
            }
        };

        var createResult = await productService.CreateProductRoot(createDto, ct);
        if (!createResult.Success || createResult.ResultObject == null)
        {
            foreach (var msg in createResult.Messages)
            {
                result.Messages.Add(msg);
            }

            if (result.Success)
            {
                result.AddErrorMessage("Failed to create product.");
            }

            return result;
        }

        var root = createResult.ResultObject;
        if (!string.IsNullOrWhiteSpace(payload.Description) ||
            !string.IsNullOrWhiteSpace(payload.PageTitle) ||
            !string.IsNullOrWhiteSpace(payload.MetaDescription))
        {
            await productService.UpdateProductRoot(root.Id, new UpdateProductRootDto
            {
                Description = payload.Description,
                PageTitle = payload.PageTitle,
                MetaDescription = payload.MetaDescription
            }, ct);
        }

        if (payload.Options is { Count: > 0 })
        {
            var optRes = await productService.SaveProductOptions(root.Id, payload.Options, ct);
            if (!optRes.Success)
            {
                foreach (var msg in optRes.Messages)
                {
                    result.Messages.Add(msg);
                }

                return result;
            }
        }

        var refreshed = await productService.GetProductRoot(root.Id, includeProducts: true, cancellationToken: ct);
        result.ResultObject = new
        {
            productRootId = root.Id,
            rootName = root.RootName,
            variantCount = refreshed?.Products.Count ?? 1,
            variantIds = refreshed?.Products.Select(p => p.Id).ToList() ?? []
        };
        return result;
    }

    private sealed class CreateProductPayload
    {
        public string RootName { get; set; } = string.Empty;
        public string? VariantName { get; set; }
        public string? Sku { get; set; }
        public string? Gtin { get; set; }
        public decimal Price { get; set; }
        public decimal CostOfGoods { get; set; }
        public bool AvailableForPurchase { get; set; } = true;
        public bool CanPurchase { get; set; } = true;
        public bool? TrackStock { get; set; }
        public int? InitialStock { get; set; }
        public Guid? TaxGroupId { get; set; }
        public string? TaxGroupName { get; set; }
        public Guid? ProductTypeId { get; set; }
        public string? ProductTypeName { get; set; }
        public List<Guid>? CollectionIds { get; set; }
        public List<Guid>? WarehouseIds { get; set; }
        public bool IsDigitalProduct { get; set; }
        public string? DigitalDeliveryMethod { get; set; }
        public int? DownloadLinkExpiryDays { get; set; }
        public int? MaxDownloadsPerLink { get; set; }
        public string? Description { get; set; }
        public string? PageTitle { get; set; }
        public string? MetaDescription { get; set; }
        public string? ShoppingFeedBrand { get; set; }
        public string? GoogleShoppingFeedCategory { get; set; }
        public List<SaveProductOptionDto>? Options { get; set; }
    }
}
