using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

[Collection("Integration Tests")]
public class Phase8CatalogOpsAndBackorderTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly IProductService _productService;
    private readonly IProductCatalogOpsService _catalogOpsService;
    private readonly IInventoryService _inventoryService;
    private readonly IBackorderPromotionService _backorderPromotionService;
    private readonly IWarehouseService _warehouseService;
    private readonly IInvoiceService _invoiceService;
    private readonly ICheckoutService _checkoutService;
    private readonly IFulfilmentSubmissionService _fulfilmentSubmissionService;

    public Phase8CatalogOpsAndBackorderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _productService = _fixture.GetService<IProductService>();
        _catalogOpsService = _fixture.GetService<IProductCatalogOpsService>();
        _inventoryService = _fixture.GetService<IInventoryService>();
        _backorderPromotionService = _fixture.GetService<IBackorderPromotionService>();
        _warehouseService = _fixture.GetService<IWarehouseService>();
        _invoiceService = _fixture.GetService<IInvoiceService>();
        _checkoutService = _fixture.GetService<ICheckoutService>();
        _fulfilmentSubmissionService = _fixture.GetService<IFulfilmentSubmissionService>();
    }

    #region First-Class Vendor & Product Tags

    [Fact]
    public async Task CreateUpdateAndFilter_FirstClassVendorAndNormalizedTags_WorksAndDeduplicatesCaseInsensitively()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Apparel", "apparel");
        var warehouse = builder.CreateWarehouse("Main Warehouse", "US");
        await builder.SaveChangesAsync();

        var createResult = await _productService.CreateProductRoot(new CreateProductRootDto
        {
            RootName = "Merino Hoodie",
            TaxGroupId = taxGroup.Id,
            ProductTypeId = productType.Id,
            WarehouseIds = [warehouse.Id],
            Vendor = "  Acme Knitwear  ",
            Tags = ["Winter", "winter", "  Organic Cotton  ", ""],
            DefaultVariant = new CreateVariantDto
            {
                Sku = "HOODIE-001",
                Price = 89m,
                CostOfGoods = 30m,
                TrackStock = true,
                InitialStock = 15
            }
        });

        createResult.Success.ShouldBeTrue();
        var rootId = createResult.ResultObject!.Id;

        var detail = await _productService.GetProductRootWithDetails(rootId);
        detail.ShouldNotBeNull();
        detail.Vendor.ShouldBe("Acme Knitwear");
        detail.Tags.Count.ShouldBe(2);
        detail.Tags.ShouldContain("Winter");
        detail.Tags.ShouldContain("Organic Cotton");

        // Autocomplete endpoints
        var vendors = await _catalogOpsService.GetVendorsAsync(new GetProductVendorsParameters { Search = "acme" });
        vendors.ShouldContain("Acme Knitwear");

        var tags = await _catalogOpsService.GetTagsAsync(new GetProductTagsParameters { Search = "win" });
        tags.Count.ShouldBe(1);
        tags[0].Name.ShouldBe("Winter");
        tags[0].ProductCount.ShouldBe(1);

        // Filter products by Vendor and Tag
        var byVendor = await _productService.QueryProductsSummary(new ProductQueryParameters { Vendor = "acme knitwear" });
        byVendor.Items.Count().ShouldBe(1);
        byVendor.Items.First().Vendor.ShouldBe("Acme Knitwear");

        var byTag = await _productService.QueryProductsSummary(new ProductQueryParameters { Tag = "ORGANIC COTTON" });
        byTag.Items.Count().ShouldBe(1);
        byTag.Items.First().Tags.ShouldContain("Organic Cotton");

        var byMissingTag = await _productService.QueryProductsSummary(new ProductQueryParameters { Tag = "nonexistent-tag" });
        byMissingTag.Items.ShouldBeEmpty();

        // Update vendor & tags
        var updateResult = await _productService.UpdateProductRoot(rootId, new UpdateProductRootDto
        {
            ClearVendor = true,
            Tags = ["Spring", "Eco"]
        });
        updateResult.Success.ShouldBeTrue();

        var updatedDetail = await _productService.GetProductRootWithDetails(rootId);
        updatedDetail!.Vendor.ShouldBeNull();
        updatedDetail.Tags.ShouldBe(["Eco", "Spring"]);
    }

    [Fact]
    public async Task BackfillVendorAndTagsFromExtendedData_MigratesLegacyProductsIdempotently()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Goods", "goods");
        var root1 = builder.CreateProductRoot("Legacy Shopify Product", taxGroup, productType);
        root1.ExtendedData["Shopify:Vendor"] = "Nordic Craft";
        root1.ExtendedData["Shopify:Tags"] = "handmade, wool, Handmade";
        var p1 = builder.CreateProduct("Legacy Shopify Product", root1);
        p1.Sku = "LEG-1";

        var root2 = builder.CreateProductRoot("Legacy Custom Product", taxGroup, productType);
        root2.ExtendedData["Vendor"] = "Studio Nine";
        root2.ExtendedData["Tags"] = new[] { "Limited", "2026" };
        var p2 = builder.CreateProduct("Legacy Custom Product", root2);
        p2.Sku = "LEG-2";
        await builder.SaveChangesAsync();

        var firstRunCount = await _catalogOpsService.BackfillVendorAndTagsFromExtendedDataAsync();
        firstRunCount.ShouldBe(2);

        var detail1 = await _productService.GetProductRootWithDetails(root1.Id);
        detail1!.Vendor.ShouldBe("Nordic Craft");
        detail1.Tags.Count.ShouldBe(2);
        detail1.Tags.ShouldContain("handmade");
        detail1.Tags.ShouldContain("wool");

        var detail2 = await _productService.GetProductRootWithDetails(root2.Id);
        detail2!.Vendor.ShouldBe("Studio Nine");
        detail2.Tags.ShouldContain("Limited");
        detail2.Tags.ShouldContain("2026");

        // Second run must be a complete no-op (idempotent)
        var secondRunCount = await _catalogOpsService.BackfillVendorAndTagsFromExtendedDataAsync();
        secondRunCount.ShouldBe(0);
    }

    #endregion

    #region Product Cloning

    [Fact]
    public async Task CloneProduct_DeepClonesIntoDraftWithUniqueSkusRemappedOptionKeysAndOptionalZeroStock()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("T-Shirts", "t-shirts");
        var collection = builder.CreateProductCollection("Summer Drop");
        var warehouse = builder.CreateWarehouse("Primary Warehouse", "US");
        await builder.SaveChangesAsync();

        var created = await _productService.CreateProductRoot(new CreateProductRootDto
        {
            RootName = "Classic Tee",
            TaxGroupId = taxGroup.Id,
            ProductTypeId = productType.Id,
            CollectionIds = [collection.Id],
            WarehouseIds = [warehouse.Id],
            Vendor = "Core Basics",
            Tags = ["Cotton", "Unisex"],
            DefaultVariant = new CreateVariantDto
            {
                Sku = "TEE-BASE",
                Price = 25m,
                CostOfGoods = 8m,
                TrackStock = true,
                InitialStock = 40
            }
        });
        created.Success.ShouldBeTrue();
        var sourceId = created.ResultObject!.Id;

        // Add Size option to generate 2 variants
        var saveOpts = await _productService.SaveProductOptions(sourceId,
        [
            new SaveProductOptionDto
            {
                Name = "Size",
                Alias = "size",
                SortOrder = 0,
                IsVariant = true,
                Values =
                [
                    new SaveOptionValueDto { Name = "Small", SortOrder = 0, SkuSuffix = "S" },
                    new SaveOptionValueDto { Name = "Large", SortOrder = 1, SkuSuffix = "L" }
                ]
            }
        ]);
        saveOpts.Success.ShouldBeTrue();

        var sourceDetail = await _productService.GetProductRootWithDetails(sourceId);
        sourceDetail!.Variants.Count.ShouldBe(2);

        // Set stock on both source variants
        foreach (var v in sourceDetail.Variants)
        {
            await _warehouseService.SetProductStock(new SetProductStockParameters
            {
                ProductId = v.Id,
                WarehouseId = warehouse.Id,
                Stock = 25
            });
        }

        // Clone 1: ZeroStock = true (default)
        var clone1Res = await _catalogOpsService.CloneProductAsync(new CloneProductParameters
        {
            SourceProductRootId = sourceId,
            NewRootName = "Classic Tee v2",
            SkuSuffix = "-V2",
            ZeroStock = true
        });
        clone1Res.Success.ShouldBeTrue();
        var clone1Detail = await _productService.GetProductRootWithDetails(clone1Res.ResultObject!.Id);
        clone1Detail.ShouldNotBeNull();
        clone1Detail.Status.ShouldBe(ProductStatus.Draft);
        clone1Detail.Vendor.ShouldBe("Core Basics");
        clone1Detail.Tags.ShouldBe(["Cotton", "Unisex"]);
        clone1Detail.CollectionIds.ShouldContain(collection.Id);
        clone1Detail.RootUrl.ShouldNotBe(sourceDetail.RootUrl);
        clone1Detail.Variants.Count.ShouldBe(2);

        // Every cloned variant SKU must be unique and VariantOptionsKey must map to the NEW cloned option value IDs
        var clonedOptionValueIds = clone1Detail.ProductOptions
            .SelectMany(o => o.Values)
            .Select(v => v.Id.ToString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sourceSkus = sourceDetail.Variants.Select(v => v.Sku).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var cv in clone1Detail.Variants)
        {
            sourceSkus.ShouldNotContain(cv.Sku);
            cv.Sku!.ShouldEndWith("-V2");
            cv.VariantOptionsKey.ShouldNotBeNullOrWhiteSpace();
            clonedOptionValueIds.ShouldContain(cv.VariantOptionsKey!);
            cv.TotalStock.ShouldBe(0);
        }

        // Clone 2: ZeroStock = false copies stock via WarehouseService and records InventoryMovement
        var clone2Res = await _catalogOpsService.CloneProductAsync(new CloneProductParameters
        {
            SourceProductRootId = sourceId,
            NewRootName = "Classic Tee v2",
            SkuSuffix = "-V2",
            ZeroStock = false
        });
        clone2Res.Success.ShouldBeTrue();
        var clone2Detail = await _productService.GetProductRootWithDetails(clone2Res.ResultObject!.Id);
        clone2Detail!.RootUrl.ShouldNotBe(clone1Detail.RootUrl);
        clone2Detail.Variants.All(v => v.TotalStock == 25).ShouldBeTrue();

        var movements = await _warehouseService.GetInventoryMovementsAsync(new InventoryMovementQueryParameters
        {
            ProductId = clone2Detail.Variants[0].Id
        });
        movements.Items.ShouldNotBeEmpty();
    }

    #endregion

    #region Cross-Product Bulk Edit

    [Fact]
    public async Task BulkEditProducts_UpdatesStatusVendorPricesCompareAtTagsCollectionsAndWarehouses()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxA = builder.CreateTaxGroup("Standard", 20m);
        var taxB = builder.CreateTaxGroup("Reduced", 5m);
        var productType = builder.CreateProductType("Goods", "goods");
        var colA = builder.CreateProductCollection("Old Collection");
        var colB = builder.CreateProductCollection("Sale Collection");
        var wh1 = builder.CreateWarehouse("Warehouse 1", "US");
        var wh2 = builder.CreateWarehouse("Warehouse 2", "US");
        await builder.SaveChangesAsync();

        var p1 = await _productService.CreateProductRoot(new CreateProductRootDto
        {
            RootName = "Bulk Item 1",
            TaxGroupId = taxA.Id,
            ProductTypeId = productType.Id,
            CollectionIds = [colA.Id],
            WarehouseIds = [wh1.Id],
            Vendor = "Old Vendor",
            Tags = ["Legacy", "Keep"],
            DefaultVariant = new CreateVariantDto { Sku = "BLK-1", Price = 100m, CostOfGoods = 40m }
        });
        var p2 = await _productService.CreateProductRoot(new CreateProductRootDto
        {
            RootName = "Bulk Item 2",
            TaxGroupId = taxA.Id,
            ProductTypeId = productType.Id,
            CollectionIds = [colA.Id],
            WarehouseIds = [wh1.Id],
            Vendor = "Old Vendor",
            Tags = ["Legacy"],
            DefaultVariant = new CreateVariantDto { Sku = "BLK-2", Price = 50m, CostOfGoods = 20m }
        });

        var bulkRes = await _catalogOpsService.BulkEditProductsAsync(new BulkEditProductsParameters
        {
            Request = new BulkEditProductsDto
            {
                ProductRootIds = [p1.ResultObject!.Id, p2.ResultObject!.Id],
                Status = ProductStatus.Active,
                TaxGroupId = taxB.Id,
                Vendor = "New Brand",
                CompareAtPriceAdjustment = new BulkCompareAtPriceAdjustmentDto
                {
                    Mode = BulkCompareAtPriceMode.SetFromCurrentPrice,
                    SetOnSale = true
                },
                PriceAdjustment = new BulkPriceAdjustmentDto
                {
                    Mode = BulkPriceAdjustmentMode.DecreasePercent,
                    Value = 10m
                },
                AddTags = ["Promo", "Featured"],
                RemoveTags = ["legacy"],
                AddCollectionIds = [colB.Id],
                RemoveCollectionIds = [colA.Id],
                AddWarehouseIds = [wh2.Id]
            }
        });

        bulkRes.Success.ShouldBeTrue();
        bulkRes.ResultObject!.ProcessedRootCount.ShouldBe(2);
        bulkRes.ResultObject.UpdatedVariantCount.ShouldBe(2);

        var d1 = await _productService.GetProductRootWithDetails(p1.ResultObject.Id);
        d1!.Vendor.ShouldBe("New Brand");
        d1.TaxGroupId.ShouldBe(taxB.Id);
        d1.Tags.ShouldContain("Keep");
        d1.Tags.ShouldContain("Promo");
        d1.Tags.ShouldContain("Featured");
        d1.Tags.ShouldNotContain("Legacy");
        d1.CollectionIds.ShouldContain(colB.Id);
        d1.CollectionIds.ShouldNotContain(colA.Id);
        d1.WarehouseIds.ShouldContain(wh2.Id);
        d1.Variants[0].PreviousPrice.ShouldBe(100m);
        d1.Variants[0].Price.ShouldBe(90m);
        d1.Variants[0].OnSale.ShouldBeTrue();

        var d2 = await _productService.GetProductRootWithDetails(p2.ResultObject.Id);
        d2!.Variants[0].PreviousPrice.ShouldBe(50m);
        d2.Variants[0].Price.ShouldBe(45m);
    }

    #endregion

    #region Cross-Location Inventory & Movement Ledger

    [Fact]
    public async Task CrossLocationInventory_ReturnsStockAcrossWarehousesAndFiltersByStatus()
    {
        var builder = _fixture.CreateDataBuilder();
        var whEast = builder.CreateWarehouse("East Hub", "US");
        var whWest = builder.CreateWarehouse("West Hub", "US");
        var prodA = builder.CreateProduct("Widget Alpha");
        prodA.Sku = "WID-A";
        var prodB = builder.CreateProduct("Widget Beta");
        prodB.Sku = "WID-B";
        var pwA = builder.CreateProductWarehouse(prodA, whEast, stock: 20, trackStock: true);
        var pwB = builder.CreateProductWarehouse(prodB, whWest, stock: 0, trackStock: true);
        pwB.AllowBackorder = true;
        pwB.BackorderLimit = 10;
        pwB.ReservedStock = 3;
        await builder.SaveChangesAsync();

        var allRows = await _warehouseService.GetCrossLocationInventoryPagedAsync(new CrossLocationInventoryQueryParameters());
        allRows.TotalItems.ShouldBe(2);
        allRows.Items.ShouldContain(i => i.WarehouseId == whEast.Id && i.WarehouseName == "East Hub" && i.AvailableStock == 20);
        allRows.Items.ShouldContain(i => i.WarehouseId == whWest.Id && i.BackorderedQuantity == 3 && i.StockStatus == "Backordered");

        var backorderedOnly = await _warehouseService.GetCrossLocationInventoryPagedAsync(new CrossLocationInventoryQueryParameters
        {
            StockStatus = "backordered"
        });
        backorderedOnly.TotalItems.ShouldBe(1);
        backorderedOnly.Items[0].Sku.ShouldBe("WID-B");

        // Adjust stock at East Hub and verify cross-location movements endpoint returns it
        var adjust = await _warehouseService.AdjustStock(new StockAdjustmentParameters
        {
            ProductId = prodA.Id,
            WarehouseId = whEast.Id,
            Adjustment = 5,
            Reason = "Cycle count",
            ActorName = "Tester"
        });
        adjust.Success.ShouldBeTrue();

        var movements = await _warehouseService.GetInventoryMovementsAsync(new InventoryMovementQueryParameters());
        movements.Items.ShouldContain(m => m.ProductId == prodA.Id && m.QuantityDelta == 5 && m.Reason == "Cycle count");
    }

    #endregion

    #region Backorders, Pre-Orders, 3PL Guard & FIFO Promotion

    [Fact]
    public async Task BackorderReservation_EnforcesBackorderLimitAndAllowsUnlimitedWhenNull()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "US");
        var cappedProduct = builder.CreateProduct("Capped Pre-Order");
        cappedProduct.Sku = "CAP-1";
        var pwCapped = builder.CreateProductWarehouse(cappedProduct, warehouse, stock: 1, trackStock: true);
        pwCapped.AllowBackorder = true;
        pwCapped.BackorderLimit = 3;

        var unlimitedProduct = builder.CreateProduct("Unlimited Backorder");
        unlimitedProduct.Sku = "UNL-1";
        var pwUnlimited = builder.CreateProductWarehouse(unlimitedProduct, warehouse, stock: 0, trackStock: true);
        pwUnlimited.AllowBackorder = true;
        pwUnlimited.BackorderLimit = null;
        await builder.SaveChangesAsync();

        // Reserve 4 (1 on-hand + 3 backorder = exact limit) -> succeeds and reports IsBackordered = true
        var capOk = await _inventoryService.ReserveStockDetailedAsync(cappedProduct.Id, warehouse.Id, 4);
        capOk.ResultObject!.Reserved.ShouldBeTrue();
        capOk.ResultObject.IsBackordered.ShouldBeTrue();
        capOk.ResultObject.RemainingAvailableStock.ShouldBe(0);

        // 1 more exceeds BackorderLimit = 3 -> rejected
        var capFail = await _inventoryService.ReserveStockDetailedAsync(cappedProduct.Id, warehouse.Id, 1);
        capFail.ResultObject!.Reserved.ShouldBeFalse();
        capFail.Messages.First().Message!.ShouldContain("Backorder limit");

        // Unlimited accepts any quantity
        var unlOk = await _inventoryService.ReserveStockDetailedAsync(unlimitedProduct.Id, warehouse.Id, 50);
        unlOk.ResultObject!.Reserved.ShouldBeTrue();
        unlOk.ResultObject.IsBackordered.ShouldBeTrue();
    }

    [Fact]
    public async Task CheckoutWithBackorderedPreOrder_RoutesToAwaitingStockBlocks3plAndPromotesFifoOnRestock()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Central Warehouse", "US");
        var shippingOption = builder.CreateShippingOption("Standard Shipping", warehouse, fixedCost: 5m);
        builder.AddServiceRegion(warehouse, "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 0m);
        var productType = builder.CreateProductType("Electronics", "electronics");
        var root = builder.CreateProductRoot("Next-Gen Console", taxGroup, productType);
        builder.AddWarehouseToProductRoot(root, warehouse, 1);
        var variant = builder.CreateProduct("Next-Gen Console", root, price: 499m);
        variant.Sku = "CON-1";
        variant.IsPreOrder = true;
        variant.ExpectedReleaseDateUtc = new DateTime(2027, 3, 15, 0, 0, 0, DateTimeKind.Utc);
        var pw = builder.CreateProductWarehouse(variant, warehouse, stock: 0, trackStock: true);
        pw.AllowBackorder = true;
        pw.BackorderLimit = 10;
        await builder.SaveChangesAsync();

        // Place Order 1 (older) for 2 units and Order 2 (newer) for 1 unit
        var invoice1 = await CreateBackorderInvoiceAsync(variant, shippingOption, quantity: 2, email: "first@example.com");
        var order1 = invoice1.Orders!.First();
        order1.Status.ShouldBe(OrderStatus.AwaitingStock);

        var lineItem1 = order1.LineItems!.First(li => li.LineItemType == LineItemType.Product);
        lineItem1.GetBackorderOrPreOrderNote().ShouldBe("Pre-Order — Expected Mar 15, 2027");

        // Ensure Order 2 has strictly later timestamp
        await Task.Delay(25);
        var invoice2 = await CreateBackorderInvoiceAsync(variant, shippingOption, quantity: 1, email: "second@example.com");
        var order2 = invoice2.Orders!.First();
        order2.Status.ShouldBe(OrderStatus.AwaitingStock);

        // Premature 3PL submission MUST be blocked while order is AwaitingStock
        var submitAttempt = await _fulfilmentSubmissionService.SubmitOrderAsync(new SubmitFulfilmentOrderParameters
        {
            OrderId = order1.Id,
            Source = FulfilmentSubmissionSource.ExplicitRelease,
            RequirePaidInvoice = false
        });
        submitAttempt.Success.ShouldBeFalse();
        submitAttempt.Messages.Any(m => m.Message!.Contains("AwaitingStock", StringComparison.OrdinalIgnoreCase)).ShouldBeTrue();

        // Replenish ONLY 1 unit: Order 1 (oldest) needs 2 -> STRICT FIFO means NEITHER promotes (Order 2 must NOT jump Order 1!)
        await _warehouseService.AdjustStock(new StockAdjustmentParameters
        {
            ProductId = variant.Id,
            WarehouseId = warehouse.Id,
            Adjustment = 1,
            Reason = "Partial delivery 1"
        });

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.FindAsync(order1.Id))!.Status.ShouldBe(OrderStatus.AwaitingStock);
        (await _fixture.DbContext.Orders.FindAsync(order2.Id))!.Status.ShouldBe(OrderStatus.AwaitingStock);

        // Replenish 1 more unit (total 2): Order 1 now promotes to ReadyToFulfill, Order 2 stays AwaitingStock!
        await _warehouseService.AdjustStock(new StockAdjustmentParameters
        {
            ProductId = variant.Id,
            WarehouseId = warehouse.Id,
            Adjustment = 1,
            Reason = "Partial delivery 2"
        });

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.FindAsync(order1.Id))!.Status.ShouldBe(OrderStatus.ReadyToFulfill);
        (await _fixture.DbContext.Orders.FindAsync(order2.Id))!.Status.ShouldBe(OrderStatus.AwaitingStock);

        // Replenish 1 final unit (total 3): Order 2 now promotes to ReadyToFulfill!
        await _warehouseService.AdjustStock(new StockAdjustmentParameters
        {
            ProductId = variant.Id,
            WarehouseId = warehouse.Id,
            Adjustment = 1,
            Reason = "Final delivery"
        });

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.FindAsync(order2.Id))!.Status.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    [Fact]
    public async Task StorefrontAvailability_SurfacesBackorderAndPreOrderExpectedDate()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("US Warehouse", "US");
        builder.AddServiceRegion(warehouse, "US");
        var shipping = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var taxGroup = builder.CreateTaxGroup("Standard", 0m);
        var productType = builder.CreateProductType("Vinyl", "vinyl");
        var root = builder.CreateProductRoot("Collector LP", taxGroup, productType);
        builder.AddWarehouseToProductRoot(root, warehouse, 1);
        var variant = builder.CreateProduct("Collector LP", root, price: 35m);
        variant.Sku = "LP-01";
        variant.IsPreOrder = true;
        variant.ExpectedReleaseDateUtc = new DateTime(2027, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var pw = builder.CreateProductWarehouse(variant, warehouse, stock: 0, trackStock: true);
        pw.AllowBackorder = true;
        pw.BackorderLimit = 50;
        await builder.SaveChangesAsync();

        var loaded = await _fixture.DbContext.Products
            .AsNoTracking()
            .Include(p => p.ProductRoot)
                .ThenInclude(pr => pr.ProductRootWarehouses)
                    .ThenInclude(prw => prw.Warehouse)
                        .ThenInclude(w => w!.ShippingOptions)
            .Include(p => p.ProductWarehouses)
                .ThenInclude(x => x.Warehouse)
                    .ThenInclude(w => w!.ShippingOptions)
            .AsSplitQuery()
            .FirstAsync(p => p.Id == variant.Id);

        var storefrontContext = new StorefrontContextService(
            new HttpContextAccessor(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            _fixture.GetService<ILocationsService>(),
            _fixture.GetService<ILocalityCatalog>(),
            _fixture.GetService<ICurrencyService>(),
            new Mock<ICountryCurrencyMappingService>().Object,
            _fixture.GetService<IExchangeRateCache>(),
            _checkoutService,
            _productService,
            _fixture.GetService<ITaxProviderManager>(),
            _fixture.GetService<IShippingOptionEligibilityService>());
        var availability = await storefrontContext.GetProductAvailabilityForLocationAsync(new ProductAvailabilityParameters
        {
            Product = loaded,
            CountryCode = "US",
            Quantity = 1
        });

        availability.CanShipToLocation.ShouldBeTrue();
        availability.HasStock.ShouldBeTrue();
        availability.IsBackorder.ShouldBeTrue();
        availability.IsPreOrder.ShouldBeTrue();
        availability.ExpectedReleaseDateUtc.ShouldBe(new DateTime(2027, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        availability.StatusMessage.ShouldContain("Pre-Order");
        availability.StatusMessage.ShouldContain("Jun 1, 2027");
    }

    #endregion

    #region Upgrade Compatibility

    [Fact]
    public async Task UpgradeCompatibility_LegacyDefaultRowsPreserveStrictOutOfStockBehavior()
    {
        // Simulate pre-Phase-8 rows with default NULL/false column values
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Legacy Warehouse", "US");
        var product = builder.CreateProduct("Legacy SKU");
        product.Sku = "LEG-OOS";
        builder.CreateProductWarehouse(product, warehouse, stock: 0, trackStock: true);
        await builder.SaveChangesAsync();

        var detail = await _productService.GetProductRootWithDetails(product.ProductRootId);
        detail.ShouldNotBeNull();
        detail.Vendor.ShouldBeNull();
        detail.Tags.ShouldBeEmpty();
        detail.Variants[0].IsPreOrder.ShouldBeFalse();
        detail.Variants[0].ExpectedReleaseDateUtc.ShouldBeNull();
        detail.Variants[0].WarehouseStock[0].AllowBackorder.ShouldBeFalse();
        detail.Variants[0].WarehouseStock[0].BackorderLimit.ShouldBeNull();

        // Zero-stock reservation on legacy product must STILL fail with Insufficient stock
        var reserve = await _inventoryService.ReserveStockAsync(product.Id, warehouse.Id, 1);
        reserve.ResultObject.ShouldBeFalse();
        reserve.Messages.First().Message!.ShouldContain("Insufficient stock");
    }

    #endregion

    private async Task<Invoice> CreateBackorderInvoiceAsync(
        Product variant,
        Core.Shipping.Models.ShippingOption shippingOption,
        int quantity,
        string email)
    {
        var basket = _checkoutService.CreateBasket("USD", "$");
        var lineItem = _checkoutService.CreateLineItem(variant, quantity);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "US");
        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "US"
        });

        var billingAddress = new Core.Locality.Models.Address
        {
            Name = "Test Buyer",
            AddressOne = "123 Test St",
            TownCity = "Austin",
            Country = "United States",
            CountryCode = "US",
            PostalCode = "78701",
            Email = email
        };
        var shippingAddress = new Core.Locality.Models.Address
        {
            Name = "Test Buyer",
            AddressOne = "123 Test St",
            TownCity = "Austin",
            Country = "United States",
            CountryCode = "US",
            PostalCode = "78701",
            Email = email
        };
        basket.BillingAddress = billingAddress;
        basket.ShippingAddress = shippingAddress;

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = billingAddress,
            ShippingAddress = shippingAddress
        };

        var shippingGroups = await _checkoutService.GetOrderGroupsAsync(new GetOrderGroupsParameters
        {
            Basket = basket,
            Session = session
        });
        shippingGroups.Success.ShouldBeTrue();

        session.SelectedShippingOptions = shippingGroups.Groups
            .ToDictionary(g => g.GroupId, _ => $"so:{shippingOption.Id}");

        var createResult = await _invoiceService.CreateOrderFromBasketAsync(basket, session);
        createResult.Success.ShouldBeTrue(string.Join("; ", createResult.Messages.Select(m => m.Message)));
        return createResult.ResultObject!;
    }
}
