using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Data;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class CreateProductProposalHandler(
    IProductService productService,
    ITaxService taxService,
    IProductTypeService productTypeService,
    IWarehouseService warehouseService,
    IProductCollectionService? collectionService = null,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null,
    SlugHelper? slugHelper = null,
    IOptions<MerchelloSettings>? settings = null) : IMcpProposalHandler
{
    private readonly SlugHelper _slugHelper = slugHelper ?? new SlugHelper();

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
        if (!McpProposalArguments<CreateProductPayload>.TryRead(arguments, out var args, out var argumentError))
        {
            return McpProposalResult.Rejected(argumentError);
        }

        var payload = args.Value;
        if (string.IsNullOrWhiteSpace(payload.RootName))
        {
            result.AddErrorMessage("rootName is required.");
            return result;
        }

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

        if (args.Has("variants"))
        {
            return McpProposalResult.Rejected("variants cannot be sent. Send options with isVariant true, and the variants are made from them.");
        }

        var digitalError = PrepareDigitalSettings(payload);
        if (digitalError != null)
        {
            return McpProposalResult.Rejected(digitalError);
        }

        if (payload.CollectionIds is { Count: > 0 } && collectionService != null)
        {
            // Only manual collections are assigned by hand
            payload.CollectionIds = payload.CollectionIds.Distinct().ToList();
            var found = await collectionService.GetCollectionsByIds(payload.CollectionIds, ct);
            var manualIds = found.Where(c => c.CollectionType == CollectionType.Manual).Select(c => c.Id).ToHashSet();
            var invalid = payload.CollectionIds.Where(id => !manualIds.Contains(id)).Select(id => (Guid?)id).FirstOrDefault();
            if (invalid.HasValue)
            {
                return McpProposalResult.Rejected($"Collection '{invalid}' was not found or adds its products automatically.");
            }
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
                result.AddErrorMessage($"TaxGroup named {McpProposalText.Quote(payload.TaxGroupName)} was not found.");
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
                result.AddErrorMessage($"ProductType named {McpProposalText.Quote(payload.ProductTypeName)} was not found.");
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
        payload.TaxGroupName = null;
        payload.ProductTypeId = resolvedProductTypeId;
        payload.ProductTypeName = null;
        payload.WarehouseIds = resolvedWarehouseIds;
        payload.VariantName ??= payload.RootName;
        if (payload.InitialStock.HasValue)
        {
            // Stock is only kept for a tracked product
            payload.TrackStock ??= true;
            if (payload.InitialStock < 0 || payload.TrackStock == false || resolvedWarehouseIds.Count == 0)
            {
                return McpProposalResult.Rejected(
                    "initialStock must be 0 or more, and needs a product with a warehouse that tracks its stock (trackStock true).");
            }
        }

        var warnings = new List<string>();
        var skipped = new List<string>(args.Ignored);
        var optionsError = McpNewProductOptions.Normalize(payload.Options ??= []) ?? PlanVariants(payload, warnings, skipped);
        if (optionsError != null)
        {
            return McpProposalResult.Rejected(optionsError);
        }

        var skuError = await FindUsedSkuAsync(payload, ct);
        if (skuError != null)
        {
            return McpProposalResult.Rejected(skuError);
        }

        warnings.AddRange(await McpProductWarnings.FindAsync(efCoreScopeProvider, [], ct));
        var createPayload = args.ToCreatePayload();
        if (payload.Variants != null)
        {
            // Each variant has its own values, so those of the product would be shown but never used
            foreach (var name in PerVariantFields)
            {
                createPayload.Remove(name);
            }
        }

        var payloadJson = McpProposalJson.Serialize(createPayload);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, [], ct);
        var preview = new McpProposalPreview
        {
            Skipped = skipped,
            Warnings = warnings,
            AffectedCount = Math.Max(1, payload.Variants?.Count ?? 1)
        };

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Create Product: {McpProposalText.Quote(payload.RootName)}",
            Summary = payload.Variants != null
                ? $"Create product {McpProposalText.Quote(payload.RootName)} with {payload.Variants.Count} variants (Price: {payload.Price:0.00})."
                : $"Create product {McpProposalText.Quote(payload.RootName)} (SKU: {(payload.Sku == null ? "auto" : McpProposalText.Quote(payload.Sku))}, Price: {payload.Price:0.00}).",
            PayloadJson = payloadJson,
            Preview = preview,
            TargetIds = [],
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = false,
            RequiredPermissions = RequiredPermissions
        };

        return result;
    }

    public Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var product = payload.Deserialize<CreateProductPayload>(McpProposalJson.Options)!;
        var labels = new Dictionary<string, string> { [string.Empty] = $"Product: {product.RootName}" };
        for (var i = 0; i < (product.Options?.Count ?? 0); i++)
        {
            labels[$"options[{i}]"] = $"ProductOption: {product.Options![i].Name}";
        }

        var notes = new Dictionary<string, string>();
        for (var i = 0; i < (product.Variants?.Count ?? 0); i++)
        {
            var variant = product.Variants![i];
            labels[$"variants[{i}]"] = $"Variant: {variant.Name}";
            for (var j = 0; j < (variant.Stock?.Count ?? 0); j++)
            {
                labels[$"variants[{i}].stock[{j}]"] = $"Variant: {variant.Name}, stock at {variant.Stock![j].WarehouseId:D}";
            }
        }

        if (product.WarehouseIds?.Count > 1)
        {
            notes["warehouseIds"] = McpVariantChanges.WarehouseOrderNote;
        }

        if (product is { InitialStock: not null, WarehouseIds.Count: > 1 })
        {
            notes["initialStock"] = $"At each of the {product.WarehouseIds.Count} warehouses.";
        }

        return Task.FromResult<McpProposalState?>(new McpProposalState
        {
            EntityLabels = labels,
            Notes = notes,
            Effects =
            [
                new McpProposalChangeItem
                {
                    Entity = labels[string.Empty],
                    Field = "Status",
                    NewValue = nameof(ProductStatus.Active),
                    Operation = "create",
                    Note = "The product is active, not a draft."
                },
                new McpProposalChangeItem
                {
                    Entity = labels[string.Empty],
                    Field = "AllowExternalCarrierShipping",
                    NewValue = "true",
                    Operation = "create",
                    Note = "The default for a new product."
                }
            ]
        });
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

        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(new { taxGroupId, hasTaxGroup, productTypeId, hasType }));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<CreateProductPayload>(proposal.PayloadJson ?? "{}", McpProposalJson.Options);
        if (payload == null || !payload.TaxGroupId.HasValue || !payload.ProductTypeId.HasValue)
        {
            result.AddErrorMessage("Invalid create product payload.");
            return result;
        }

        var skuError = await FindUsedSkuAsync(payload, ct);
        if (skuError != null)
        {
            return McpProposalResult.NotApplied(skuError);
        }

        var texts = new UpdateProductRootDto
        {
            Description = payload.Description,
            PageTitle = payload.PageTitle,
            MetaDescription = payload.MetaDescription
        };
        var hasTexts = payload.Description != null || payload.PageTitle != null || payload.MetaDescription != null;
        var options = payload.Options ?? [];
        var variants = payload.Variants ?? [];

        // A product that takes more than one step stays a draft until all of them are saved, so a half-made one is never sold
        var startsAsDraft = hasTexts || options.Count > 0;
        var firstVariant = variants.FirstOrDefault();
        var create = new CreateProductRootDto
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
            Status = startsAsDraft ? ProductStatus.Draft : ProductStatus.Active,
            // Saving the options replaces this variant with the listed ones
            DefaultVariant = new CreateVariantDto
            {
                Name = payload.VariantName ?? payload.RootName,
                Sku = payload.Sku,
                Gtin = payload.Gtin,
                Price = firstVariant?.Price ?? payload.Price,
                CostOfGoods = firstVariant?.CostOfGoods ?? payload.CostOfGoods,
                AvailableForPurchase = firstVariant?.AvailableForPurchase ?? payload.AvailableForPurchase,
                CanPurchase = firstVariant?.CanPurchase ?? payload.CanPurchase,
                TrackStock = firstVariant?.Stock?.FirstOrDefault()?.TrackStock ?? payload.TrackStock,
                InitialStock = payload.InitialStock
            }
        };

        var progress = context.Progress;
        ProductRoot root = null!;
        progress.AddStep(
            startsAsDraft ? $"product {McpProposalText.Quote(payload.RootName)} as a draft that is not in the shop" : $"product {McpProposalText.Quote(payload.RootName)}",
            "Failed to create product.",
            () => productService.CreateProductRoot(create, ct),
            created => root = created);
        if (hasTexts)
        {
            progress.AddStep("its texts", "Failed to save the product texts.", () => productService.UpdateProductRoot(root.Id, texts, ct));
        }

        if (options.Count > 0)
        {
            progress.AddStep("its options", "Failed to save the options.", () => productService.SaveProductOptions(root.Id, options, ct));
        }

        AddVariantSteps(progress, () => root.Id, variants, ct);
        if (startsAsDraft)
        {
            progress.AddStep(
                "showing the product in the shop",
                "Failed to show the product in the shop.",
                () => productService.UpdateProductRoot(root.Id, new UpdateProductRootDto { Status = ProductStatus.Active }, ct));
        }

        if (await progress.RunStepsAsync() is { } failed)
        {
            return failed;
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

    /// <summary>
    /// The product service makes the variants from the options with its own values. This gives each one the listed values.
    /// </summary>
    private void AddVariantSteps(
        McpProposalProgress progress,
        Func<Guid> productRootId,
        List<McpNewProductVariant> variants,
        CancellationToken ct)
    {
        List<Guid>? ids = null;

        // The services move the default away from a variant that cannot be bought. The first variant is the default, so
        // it is the first that can be bought and the last that cannot.
        var indexes = Enumerable.Range(0, variants.Count);
        if (variants.Count > 0 && !CanBeBought(variants[0]))
        {
            indexes = indexes.Reverse();
        }

        foreach (var index in indexes)
        {
            var variant = variants[index];
            progress.AddStep($"variant {McpProposalText.Quote(variant.Name)}", $"Failed to save variant {McpProposalText.Quote(variant.Name)}.", async () =>
            {
                ids ??= await FindMadeVariantsAsync(productRootId(), variants.Count, ct);
                if (ids == null)
                {
                    var failed = new CrudResult<Product>();
                    failed.AddErrorMessage("The variants of the product are not the listed ones.");
                    return failed;
                }

                return await productService.UpdateVariant(
                    productRootId(),
                    ids[index],
                    new UpdateVariantDto
                    {
                        Name = variant.Name,
                        Sku = variant.Sku,
                        Price = variant.Price,
                        CostOfGoods = variant.CostOfGoods,
                        AvailableForPurchase = variant.AvailableForPurchase,
                        CanPurchase = variant.CanPurchase,
                        WarehouseStock = variant.Stock?.Select(s => new UpdateWarehouseStockDto
                        {
                            WarehouseId = s.WarehouseId,
                            Stock = s.InitialStock,
                            TrackStock = s.TrackStock
                        }).ToList()
                    },
                    ct);
            });
        }
    }

    private static bool CanBeBought(McpNewProductVariant variant) =>
        variant.AvailableForPurchase &&
        variant.CanPurchase &&
        (variant.Stock == null || variant.Stock.Any(s => !s.TrackStock || s.InitialStock > 0));

    /// <summary>
    /// The IDs of the variants that were made, in the order in which the proposal lists them.
    /// </summary>
    private async Task<List<Guid>?> FindMadeVariantsAsync(Guid productRootId, int count, CancellationToken ct)
    {
        var root = await productService.GetProductRoot(productRootId, includeProducts: true, cancellationToken: ct);
        var made = (root?.Products ?? []).Where(p => p.VariantOptionsKey != null).ToDictionary(p => p.VariantOptionsKey!, p => p.Id);
        var keys = (root?.ProductOptions ?? [])
            .Where(o => o.IsVariant)
            .OrderBy(o => o.SortOrder)
            .Select(o => o.ProductOptionValues.OrderBy(v => v.SortOrder))
            .CartesianObjects()
            .Select(combination => combination.GenerateVariantKeyName().Key)
            .ToList();
        return keys.Count == count && made.Count == count && keys.All(made.ContainsKey)
            ? keys.Select(k => made[k]).ToList()
            : null;
    }

    /// <summary>
    /// Lists the variants that the options make, each with the values it will have.
    /// </summary>
    private string? PlanVariants(CreateProductPayload payload, List<string> warnings, List<string> skipped)
    {
        var options = payload.Options ?? [];
        if (!options.Any(o => o.IsVariant))
        {
            return null;
        }

        if (payload.Gtin != null)
        {
            skipped.Add($"The GTIN {McpProposalText.Quote(payload.Gtin)} belongs to one variant, so it was not applied. Set it on the right variant afterwards.");
            payload.Gtin = null;
        }

        if (options.Any(o => o.IsVariant && o.Values.Any(v => v.PriceAdjustment != 0m || v.CostAdjustment != 0m)))
        {
            warnings.Add("The price and cost adjustments of an option that makes variants are saved with the option, but they do not change the price of a variant. Every variant gets the price that is listed for it.");
        }

        var combinations = McpNewProductOptions.Combine(options);
        payload.Variants = combinations.Select((combination, i) => new McpNewProductVariant
        {
            Name = McpNewProductOptions.VariantName(combination),
            Sku = McpNewProductOptions.Sku(payload.Sku, payload.RootName, combination, _slugHelper),
            Price = payload.Price,
            CostOfGoods = payload.CostOfGoods,
            AvailableForPurchase = payload.AvailableForPurchase,
            CanPurchase = payload.CanPurchase,
            Default = i == 0,
            Stock = payload.TrackStock.HasValue
                ? (payload.WarehouseIds ?? []).Select(id => new McpNewProductStock
                {
                    WarehouseId = id,
                    InitialStock = payload.InitialStock ?? 0,
                    TrackStock = payload.TrackStock.Value
                }).ToList()
                : null
        }).ToList();

        // The product service first gives the variants its own SKUs, so these have to be free as well
        var generated = GeneratedSkus(payload);
        for (var i = 0; i < generated.Count; i++)
        {
            var sku = payload.Variants[i].Sku;
            if (generated.Where((_, j) => j != i).Contains(sku, StringComparer.OrdinalIgnoreCase))
            {
                return $"SKU {McpProposalText.Quote(sku)} of variant {McpProposalText.Quote(payload.Variants[i].Name)} is also made from the name of another variant. Use another SKU or skuSuffix.";
            }
        }

        return McpNewProductOptions.CheckSkus(payload.Variants.Select(v => v.Sku!).ToList()) ??
               McpNewProductOptions.CheckSkus(generated);
    }

    /// <summary>
    /// The SKUs the product service gives the variants for a moment, before they get the listed ones.
    /// </summary>
    private List<string> GeneratedSkus(CreateProductPayload payload) =>
        (payload.Variants ?? []).Select(v => McpNewProductOptions.GeneratedSku(payload.RootName, v.Name, _slugHelper)).ToList();

    private async Task<string?> FindUsedSkuAsync(CreateProductPayload payload, CancellationToken ct)
    {
        List<string> skus = [.. (payload.Variants ?? []).Select(v => v.Sku!), .. GeneratedSkus(payload)];
        if (payload.Variants == null && payload.Sku != null)
        {
            skus.Add(payload.Sku);
        }

        if (skus.Count == 0 || efCoreScopeProvider == null)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var used = await scope.ExecuteWithContextAsync(async db =>
            await db.Products.AsNoTracking()
                .Where(p => p.Sku != null && skus.Contains(p.Sku))
                .Select(p => p.Sku)
                .FirstOrDefaultAsync(ct));
        scope.Complete();
        return used == null ? null : $"SKU {McpProposalText.Quote(used)} already exists. Use another SKU, or another product name when it is made from the name.";
    }

    /// <summary>
    /// Fills in what the product service would add by itself to a digital product, and refuses what it would drop.
    /// </summary>
    private string? PrepareDigitalSettings(CreateProductPayload payload)
    {
        if (!payload.IsDigitalProduct)
        {
            return payload.DigitalDeliveryMethod != null || payload.DownloadLinkExpiryDays.HasValue || payload.MaxDownloadsPerLink.HasValue
                ? "digitalDeliveryMethod, downloadLinkExpiryDays and maxDownloadsPerLink need isDigitalProduct true."
                : null;
        }

        if (payload.WarehouseIds is { Count: > 0 } || payload.TrackStock.HasValue || payload.InitialStock.HasValue)
        {
            return "A digital product has no warehouses and no stock. Leave out warehouseIds, trackStock and initialStock.";
        }

        if (payload.DownloadLinkExpiryDays < 0 || payload.MaxDownloadsPerLink < 0)
        {
            return "downloadLinkExpiryDays and maxDownloadsPerLink must be 0 or more.";
        }

        var method = DigitalDeliveryMethod.InstantDownload;
        if (payload.DigitalDeliveryMethod != null && !Enum.TryParse(payload.DigitalDeliveryMethod, ignoreCase: true, out method))
        {
            return $"digitalDeliveryMethod must be one of: {string.Join(", ", Enum.GetNames<DigitalDeliveryMethod>())}.";
        }

        payload.DigitalDeliveryMethod = method.ToString();
        payload.DownloadLinkExpiryDays ??= settings?.Value.DefaultDownloadLinkExpiryDays;
        payload.MaxDownloadsPerLink ??= settings?.Value.DefaultMaxDownloadsPerLink;
        return null;
    }

    private static readonly string[] PerVariantFields =
    [
        "variantName", "sku", "gtin", "price", "costOfGoods", "availableForPurchase", "canPurchase", "trackStock", "initialStock"
    ];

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
        public List<McpNewProductVariant>? Variants { get; set; }
    }
}
