using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Warehouses.Factories;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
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
    private readonly IPaymentService _paymentService;
    private readonly IShipmentService _shipmentService;
    private readonly IStorefrontCatalogService _storefrontCatalogService;
    private readonly IProductBundleService _productBundleService;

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
        _paymentService = _fixture.GetService<IPaymentService>();
        _shipmentService = _fixture.GetService<IShipmentService>();
        _storefrontCatalogService = _fixture.GetService<IStorefrontCatalogService>();
        _productBundleService = _fixture.GetService<IProductBundleService>();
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

        // Place Order 1 (older) for 2 units and Order 2 (newer) for 1 unit, and settle payments on both
        var invoice1 = await CreateBackorderInvoiceAsync(variant, shippingOption, quantity: 2, email: "first@example.com");
        await RecordFullPaymentAsync(invoice1, "txn-bo-1");
        var order1 = invoice1.Orders!.First();
        order1.Status.ShouldBe(OrderStatus.AwaitingStock);

        var lineItem1 = order1.LineItems!.First(li => li.LineItemType == LineItemType.Product);
        lineItem1.GetBackorderOrPreOrderNote().ShouldBe("Pre-Order — Expected Mar 15, 2027");

        // Ensure Order 2 has strictly later timestamp
        await Task.Delay(25);
        var invoice2 = await CreateBackorderInvoiceAsync(variant, shippingOption, quantity: 1, email: "second@example.com");
        await RecordFullPaymentAsync(invoice2, "txn-bo-2");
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

    #region Phase 8 Adversarial Audit Regressions

    [Fact]
    public async Task P0_01_BasketAvailability_BackorderAndPreOrderItems_AreOrderableAndRespectCap()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("US Warehouse", "US");
        builder.AddServiceRegion(warehouse, "US");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var taxGroup = builder.CreateTaxGroup("Standard", 0m);
        var productType = builder.CreateProductType("Merch", "merch");
        var root = builder.CreateProductRoot("Limited Vinyl", taxGroup, productType);
        builder.AddWarehouseToProductRoot(root, warehouse, 1);
        var variant = builder.CreateProduct("Limited Vinyl", root, price: 40m);
        variant.Sku = "VIN-CAP";
        variant.IsPreOrder = true;
        variant.ExpectedReleaseDateUtc = new DateTime(2027, 8, 10, 0, 0, 0, DateTimeKind.Utc);
        var pw = builder.CreateProductWarehouse(variant, warehouse, stock: 0, trackStock: true);
        pw.AllowBackorder = true;
        pw.BackorderLimit = 3;
        await builder.SaveChangesAsync();

        var storefrontContext = CreateStorefrontContextService();

        // Quantity within backorder cap (3) -> AllItemsAvailable MUST be true with backorder/pre-order flags
        var okBasket = _checkoutService.CreateBasket("USD", "$");
        var okLine = _checkoutService.CreateLineItem(variant, 3);
        await _checkoutService.AddToBasketAsync(okBasket, okLine, "US");
        var okAvail = await storefrontContext.GetBasketAvailabilityAsync(okBasket.LineItems, "US");
        okAvail.AllItemsAvailable.ShouldBeTrue();
        var okItem = okAvail.Items.Single(i => i.LineItemId == okLine.Id);
        okItem.HasStock.ShouldBeTrue();
        okItem.IsBackorder.ShouldBeTrue();
        okItem.IsPreOrder.ShouldBeTrue();
        okItem.ExpectedReleaseDateUtc.ShouldBe(new DateTime(2027, 8, 10, 0, 0, 0, DateTimeKind.Utc));

        // Quantity exceeding cap (4 > 3) -> blocked cleanly
        var overBasket = _checkoutService.CreateBasket("USD", "$");
        var overLine = _checkoutService.CreateLineItem(variant, 4);
        await _checkoutService.AddToBasketAsync(overBasket, overLine, "US");
        var overAvail = await storefrontContext.GetBasketAvailabilityAsync(overBasket.LineItems, "US");
        overAvail.AllItemsAvailable.ShouldBeFalse();
        overAvail.Items.Single(i => i.LineItemId == overLine.Id).HasStock.ShouldBeFalse();

        // Product availability also exposes AllowBackorder and MaxOrderableQuantity (P1-08)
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
        var prodAvail = await storefrontContext.GetProductAvailabilityForLocationAsync(new ProductAvailabilityParameters
        {
            Product = loaded,
            CountryCode = "US",
            Quantity = 1
        });
        prodAvail.AllowBackorder.ShouldBeTrue();
        prodAvail.MaxOrderableQuantity.ShouldBe(3);
    }

    [Fact]
    public async Task P0_03_FulfilmentSync_WithBackorderedAwaitingStockOrders_DoesNotFabricatePhantomStock()
    {
        var builder = _fixture.CreateDataBuilder();
        var providerConfig = builder.CreateFulfilmentProviderConfiguration("shipbob", "ShipBob Test");
        providerConfig.InventorySyncMode = InventorySyncMode.Full;
        var supplier = builder.CreateSupplier("3PL Supplier", "SUP-3PL");
        supplier.DefaultFulfilmentProviderConfigurationId = providerConfig.Id;
        var warehouse = builder.CreateWarehouse("3PL Hub", "US");
        warehouse.SupplierId = supplier.Id;
        warehouse.FulfilmentProviderConfigurationId = providerConfig.Id;
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        builder.AddServiceRegion(warehouse, "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 0m);
        var productType = builder.CreateProductType("Goods", "goods");
        var root = builder.CreateProductRoot("Backordered Gadget", taxGroup, productType);
        builder.AddWarehouseToProductRoot(root, warehouse, 1);
        var variant = builder.CreateProduct("Backordered Gadget", root, price: 50m);
        variant.Sku = "GAD-3PL";
        var pw = builder.CreateProductWarehouse(variant, warehouse, stock: 0, trackStock: true);
        pw.AllowBackorder = true;
        pw.BackorderLimit = 20;
        await builder.SaveChangesAsync();

        // Create a paid AwaitingStock order for 10 units -> Stock = 0, ReservedStock = 10
        var invoice = await CreateBackorderInvoiceAsync(variant, shippingOption, quantity: 10, email: "3pl@example.com");
        await RecordFullPaymentAsync(invoice, "txn-3pl-1");
        var orderId = invoice.Orders!.First().Id;

        var providerMock = new Mock<IFulfilmentProvider>();
        var reportedAvailable = 0;
        providerMock.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata
        {
            Key = "shipbob",
            DisplayName = "ShipBob",
            SupportsInventorySync = true
        });
        providerMock
            .Setup(p => p.GetInventoryLevelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [new FulfilmentInventoryLevel { Sku = "GAD-3PL", AvailableQuantity = reportedAvailable }]);

        var registered = new RegisteredFulfilmentProvider(providerMock.Object, providerConfig);

        var managerMock = new Mock<IFulfilmentProviderManager>();
        managerMock
            .Setup(m => m.GetConfiguredProviderAsync(providerConfig.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered);

        var syncService = new FulfilmentSyncService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            managerMock.Object,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentSyncService>.Instance,
            new InventoryMovementFactory(),
            _fixture.GetService<IStoreContext>());

        // Poll #1: 3PL reports Available = 0 -> Stock MUST remain 0, order MUST stay AwaitingStock!
        var log1 = await syncService.SyncInventoryAsync(providerConfig.Id);
        log1.Status.ShouldBe(FulfilmentSyncStatus.Completed);

        _fixture.DbContext.ChangeTracker.Clear();
        var afterZero = await _fixture.DbContext.ProductWarehouses.FirstAsync(x => x.ProductId == variant.Id);
        afterZero.Stock.ShouldBe(0);
        afterZero.ReservedStock.ShouldBe(10);
        (await _fixture.DbContext.Orders.FindAsync(orderId))!.Status.ShouldBe(OrderStatus.AwaitingStock);

        // Poll #2 & Poll #3: 3PL reports Available = 4 (still < 10 needed by order) -> Stock MUST stay 4 across repeated polls!
        reportedAvailable = 4;
        await syncService.SyncInventoryAsync(providerConfig.Id);
        await syncService.SyncInventoryAsync(providerConfig.Id);

        _fixture.DbContext.ChangeTracker.Clear();
        var afterFour = await _fixture.DbContext.ProductWarehouses.FirstAsync(x => x.ProductId == variant.Id);
        afterFour.Stock.ShouldBe(4);
        afterFour.ReservedStock.ShouldBe(10);
        (await _fixture.DbContext.Orders.FindAsync(orderId))!.Status.ShouldBe(OrderStatus.AwaitingStock);
    }

    [Fact]
    public async Task P0_04_BackorderPromotion_MultiLineFifoPreventsStealing_AndIgnoresUnpaidUntilSettled()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Central", "US");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        builder.AddServiceRegion(warehouse, "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 0m);
        var productType = builder.CreateProductType("Parts", "parts");

        var rootA = builder.CreateProductRoot("Part A", taxGroup, productType);
        builder.AddWarehouseToProductRoot(rootA, warehouse, 1);
        var prodA = builder.CreateProduct("Part A", rootA, price: 20m);
        prodA.Sku = "PART-A";
        var pwA = builder.CreateProductWarehouse(prodA, warehouse, stock: 0, trackStock: true);
        pwA.AllowBackorder = true;

        var rootB = builder.CreateProductRoot("Part B", taxGroup, productType);
        builder.AddWarehouseToProductRoot(rootB, warehouse, 1);
        var prodB = builder.CreateProduct("Part B", rootB, price: 30m);
        prodB.Sku = "PART-B";
        var pwB = builder.CreateProductWarehouse(prodB, warehouse, stock: 0, trackStock: true);
        pwB.AllowBackorder = true;
        await builder.SaveChangesAsync();

        // Order 0 (oldest): UNPAID abandoned order for Part A x10 -> MUST NOT promote or block paid orders!
        var unpaidInvoice = await CreateBackorderInvoiceAsync(prodA, shippingOption, quantity: 10, email: "unpaid@example.com");
        var unpaidOrderId = unpaidInvoice.Orders!.First().Id;
        await Task.Delay(25);

        // Order 1 (paid, older): needs Part A x1 AND Part B x10
        var multiInvoice = await CreateMultiItemBackorderInvoiceAsync(
            [(prodA, 1), (prodB, 10)], shippingOption, "multi@example.com");
        await RecordFullPaymentAsync(multiInvoice, "txn-multi-1");
        var multiOrderId = multiInvoice.Orders!.First().Id;
        await Task.Delay(25);

        // Order 2 (paid, newer): needs Part A x10
        var laterInvoice = await CreateBackorderInvoiceAsync(prodA, shippingOption, quantity: 10, email: "later@example.com");
        await RecordFullPaymentAsync(laterInvoice, "txn-later-2");
        var laterOrderId = laterInvoice.Orders!.First().Id;

        // Restock ONLY Part A = 10 (Part B = 0):
        // - Unpaid Order 0 is ignored
        // - Paid Order 1 needs Part A (1) + Part B (10) -> blocked on Part B, reserves its 1 unit of Part A
        // - Paid Order 2 needs Part A (10) -> only 9 remain after Order 1's claim -> MUST NOT steal Part A!
        await _warehouseService.AdjustStock(new StockAdjustmentParameters
        {
            ProductId = prodA.Id,
            WarehouseId = warehouse.Id,
            Adjustment = 10,
            Reason = "Partial restock A"
        });

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.FindAsync(unpaidOrderId))!.Status.ShouldBe(OrderStatus.AwaitingStock);
        (await _fixture.DbContext.Orders.FindAsync(multiOrderId))!.Status.ShouldBe(OrderStatus.AwaitingStock);
        (await _fixture.DbContext.Orders.FindAsync(laterOrderId))!.Status.ShouldBe(OrderStatus.AwaitingStock);

        // Now restock Part B = 10 -> Order 1 promotes (consuming 1 A + 10 B); Order 2 still needs 10 A (9 left)
        await _warehouseService.AdjustStock(new StockAdjustmentParameters
        {
            ProductId = prodB.Id,
            WarehouseId = warehouse.Id,
            Adjustment = 10,
            Reason = "Restock B"
        });

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.FindAsync(multiOrderId))!.Status.ShouldBe(OrderStatus.ReadyToFulfill);
        (await _fixture.DbContext.Orders.FindAsync(laterOrderId))!.Status.ShouldBe(OrderStatus.AwaitingStock);

        // Now add 11 more Part A (total 21: 1 for Order 1, 10 for Order 2, 10 left for unpaid Order 0)
        // Order 2 promotes immediately, while unpaid Order 0 stays AwaitingStock!
        await _warehouseService.AdjustStock(new StockAdjustmentParameters
        {
            ProductId = prodA.Id,
            WarehouseId = warehouse.Id,
            Adjustment = 11,
            Reason = "Restock A full"
        });

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.FindAsync(laterOrderId))!.Status.ShouldBe(OrderStatus.ReadyToFulfill);
        (await _fixture.DbContext.Orders.FindAsync(unpaidOrderId))!.Status.ShouldBe(OrderStatus.AwaitingStock);

        // Finally, payment settles on Order 0 AFTER stock already arrived -> PaymentCreatedNotification promotes Order 0!
        await RecordFullPaymentAsync(unpaidInvoice, "txn-unpaid-settled");

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.FindAsync(unpaidOrderId))!.Status.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    [Fact]
    public async Task P0_02_P1_06_P2_07_P2_08_BulkEditGuardsAndTagsBehaviour()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Goods", "goods");
        var wh1 = builder.CreateWarehouse("Warehouse 1", "US");
        var wh2 = builder.CreateWarehouse("Warehouse 2", "US");
        await builder.SaveChangesAsync();

        var created = await _productService.CreateProductRoot(new CreateProductRootDto
        {
            RootName = "Guarded Product",
            TaxGroupId = taxGroup.Id,
            ProductTypeId = productType.Id,
            WarehouseIds = [wh1.Id, wh2.Id],
            Vendor = "KeepMe",
            Tags = ["OrphanSoon"],
            DefaultVariant = new CreateVariantDto
            {
                Sku = "GRD-1",
                Price = 80m,
                CostOfGoods = 30m,
                TrackStock = true,
                InitialStock = 5
            }
        });
        created.Success.ShouldBeTrue();
        var rootId = created.ResultObject!.Id;
        var detail = await _productService.GetProductRootWithDetails(rootId);
        var variantId = detail!.Variants[0].Id;

        // P0-02: Whitespace-only vendor with ClearVendor = false MUST be rejected
        var whitespaceVendor = await _catalogOpsService.BulkEditProductsAsync(new BulkEditProductsParameters
        {
            Request = new BulkEditProductsDto
            {
                ProductRootIds = [rootId],
                Vendor = "   ",
                ClearVendor = false
            }
        });
        whitespaceVendor.Success.ShouldBeFalse();

        // P2-07: Relative compare-at mode (IncreasePercent) MUST skip variants with null PreviousPrice
        var relCompare = await _catalogOpsService.BulkEditProductsAsync(new BulkEditProductsParameters
        {
            Request = new BulkEditProductsDto
            {
                ProductRootIds = [rootId],
                CompareAtPriceAdjustment = new BulkCompareAtPriceAdjustmentDto
                {
                    Mode = BulkCompareAtPriceMode.IncreasePercent,
                    Value = 20m
                }
            }
        });
        relCompare.Success.ShouldBeTrue();
        (await _productService.GetProductRootWithDetails(rootId))!.Variants[0].PreviousPrice.ShouldBeNull();

        // P1-06: Reserve 1 unit at wh2 -> removing wh2 MUST be blocked (skipped with error)
        (await _inventoryService.ReserveStockAsync(variantId, wh2.Id, 1)).ResultObject.ShouldBeTrue();
        var blockedRemove = await _catalogOpsService.BulkEditProductsAsync(new BulkEditProductsParameters
        {
            Request = new BulkEditProductsDto
            {
                ProductRootIds = [rootId],
                RemoveWarehouseIds = [wh2.Id]
            }
        });
        blockedRemove.Success.ShouldBeTrue();
        blockedRemove.ResultObject!.SkippedCount.ShouldBe(1);
        blockedRemove.ResultObject.Errors.ShouldNotBeEmpty();

        // Release reservation -> removing wh2 removes BOTH ProductRootWarehouse AND zero-reserved ProductWarehouse row
        await _inventoryService.ReleaseReservationAsync(variantId, wh2.Id, 1);
        var allowedRemove = await _catalogOpsService.BulkEditProductsAsync(new BulkEditProductsParameters
        {
            Request = new BulkEditProductsDto
            {
                ProductRootIds = [rootId],
                RemoveWarehouseIds = [wh2.Id],
                RemoveTags = ["OrphanSoon"]
            }
        });
        allowedRemove.Success.ShouldBeTrue();
        allowedRemove.ResultObject!.ProcessedRootCount.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.ProductWarehouses.AnyAsync(pw => pw.ProductId == variantId && pw.WarehouseId == wh2.Id))
            .ShouldBeFalse();

        // P2-08: Removing the last usage of a tag hides it from GetTagsAsync (ProductCount == 0 omitted)
        var tagsAfter = await _catalogOpsService.GetTagsAsync(new GetProductTagsParameters());
        tagsAfter.ShouldNotContain(t => t.Name == "OrphanSoon");
    }

    [Fact]
    public async Task P1_04_P2_09_StorefrontCatalog_IncludesTagsBackorderSummaryAndInStockOnlyBackorders()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("US Hub", "US");
        builder.AddServiceRegion(warehouse, "US");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var taxGroup = builder.CreateTaxGroup("Standard", 0m);
        var productType = builder.CreateProductType("Books", "books");
        await builder.SaveChangesAsync();

        var created = await _productService.CreateProductRoot(new CreateProductRootDto
        {
            RootName = "Signed First Edition",
            TaxGroupId = taxGroup.Id,
            ProductTypeId = productType.Id,
            WarehouseIds = [warehouse.Id],
            Tags = ["Collectible", "Signed"],
            DefaultVariant = new CreateVariantDto
            {
                Sku = "BOOK-01",
                Price = 45m,
                CostOfGoods = 15m,
                TrackStock = true,
                InitialStock = 0
            }
        });
        created.Success.ShouldBeTrue();
        var rootId = created.ResultObject!.Id;
        var detail = await _productService.GetProductRootWithDetails(rootId);
        var variantId = detail!.Variants[0].Id;

        // Publish as Active and enable pre-order + backorder
        await _productService.UpdateProductRoot(rootId, new UpdateProductRootDto { Status = ProductStatus.Active });
        await _productService.UpdateVariant(rootId, variantId, new UpdateVariantDto
        {
            IsPreOrder = true,
            ExpectedReleaseDateUtc = new DateTime(2027, 9, 1, 0, 0, 0, DateTimeKind.Utc),
            WarehouseStock =
            [
                new UpdateWarehouseStockDto
                {
                    WarehouseId = warehouse.Id,
                    Stock = 0,
                    TrackStock = true,
                    AllowBackorder = true,
                    BackorderLimit = 25
                }
            ]
        });

        // P1-04: GetProductAsync MUST populate Tags
        var productDto = await _storefrontCatalogService.GetProductAsync(rootId.ToString());
        productDto.ShouldNotBeNull();
        productDto.Tags.ShouldContain("Collectible");
        productDto.Tags.ShouldContain("Signed");

        // P2-09: GetProductsAsync with InStockOnly = true MUST include purchasable backorder product + summary fields
        var catalogPage = await _storefrontCatalogService.GetProductsAsync(new CatalogQueryParameters
        {
            InStockOnly = true
        });
        var summary = catalogPage.Items.FirstOrDefault(i => i.Id == rootId);
        summary.ShouldNotBeNull();
        summary.AllowsBackorder.ShouldBeTrue();
        summary.IsBackorderAvailable.ShouldBeTrue();
        summary.IsPreOrder.ShouldBeTrue();
        summary.EarliestExpectedReleaseDateUtc.ShouldBe(new DateTime(2027, 9, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task P1_05_ExplodedBundleWithBackorderComponents_IsOrderableThroughWarehouseAndStorefront()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("US Hub", "US");
        builder.AddServiceRegion(warehouse, "US");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var taxGroup = builder.CreateTaxGroup("Standard", 0m);
        var productType = builder.CreateProductType("Kits", "kits");

        var compRoot = builder.CreateProductRoot("Battery Cell", taxGroup, productType);
        builder.AddWarehouseToProductRoot(compRoot, warehouse, 1);
        var component = builder.CreateProduct("Battery Cell", compRoot, price: 10m);
        component.Sku = "CELL-1";
        var compPw = builder.CreateProductWarehouse(component, warehouse, stock: 0, trackStock: true);
        compPw.AllowBackorder = true;
        compPw.BackorderLimit = 6;

        var bundleRoot = builder.CreateProductRoot("2-Pack Battery Kit", taxGroup, productType);
        builder.AddWarehouseToProductRoot(bundleRoot, warehouse, 1);
        var bundle = builder.CreateProduct("2-Pack Battery Kit", bundleRoot, price: 18m);
        bundle.Sku = "KIT-2";
        builder.CreateProductWarehouse(bundle, warehouse, stock: 0, trackStock: true);
        await builder.SaveChangesAsync();

        var saveBundle = await _productBundleService.SaveBundleConfigAsync(bundle.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = component.Id, Quantity = 2 }]
        });
        saveBundle.Success.ShouldBeTrue();

        // Component allows 6 backordered units; 2 per kit -> kit capacity = 3 backorderable kits
        var capacity = await _productBundleService.CalculateBundleStockCapacityAsync(bundle.Id, warehouse.Id);
        capacity.ImmediateAvailable.ShouldBe(0);
        capacity.AllowsBackorder.ShouldBeTrue();
        capacity.MaxOrderableQuantity.ShouldBe(3);

        // WarehouseService.SelectWarehouseForProduct selects the warehouse via backorder capacity
        var loadedBundle = await _fixture.DbContext.Products
            .AsNoTracking()
            .Include(p => p.ProductRoot)
                .ThenInclude(pr => pr.ProductRootWarehouses)
                    .ThenInclude(prw => prw.Warehouse)
                        .ThenInclude(w => w!.ShippingOptions)
            .Include(p => p.ProductWarehouses)
                .ThenInclude(x => x.Warehouse)
                    .ThenInclude(w => w!.ShippingOptions)
            .AsSplitQuery()
            .FirstAsync(p => p.Id == bundle.Id);

        var selected = await _warehouseService.SelectWarehouseForProduct(new SelectWarehouseForProductParameters
        {
            Product = loadedBundle,
            ShippingAddress = new Core.Locality.Models.Address { CountryCode = "US" },
            Quantity = 2
        });
        selected.Success.ShouldBeTrue();
        selected.IsBackorder.ShouldBeTrue();
        selected.Warehouse!.Id.ShouldBe(warehouse.Id);

        // StorefrontContextService reports HasStock = true, IsBackorder = true, MaxOrderableQuantity = 3
        var storefrontContext = CreateStorefrontContextService();
        var avail = await storefrontContext.GetProductAvailabilityForLocationAsync(new ProductAvailabilityParameters
        {
            Product = loadedBundle,
            CountryCode = "US",
            Quantity = 2
        });
        avail.HasStock.ShouldBeTrue();
        avail.IsBackorder.ShouldBeTrue();
        avail.MaxOrderableQuantity.ShouldBe(3);
    }

    [Fact]
    public async Task P1_07_ShipmentService_CreateShipmentsFromOrder_RejectsAwaitingStockAndOnHold()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "US");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        builder.AddServiceRegion(warehouse, "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 0m);
        var productType = builder.CreateProductType("Goods", "goods");
        var root = builder.CreateProductRoot("Backorder Widget", taxGroup, productType);
        builder.AddWarehouseToProductRoot(root, warehouse, 1);
        var variant = builder.CreateProduct("Backorder Widget", root, price: 25m);
        variant.Sku = "SHP-BO";
        var pw = builder.CreateProductWarehouse(variant, warehouse, stock: 0, trackStock: true);
        pw.AllowBackorder = true;
        await builder.SaveChangesAsync();

        var invoice = await CreateBackorderInvoiceAsync(variant, shippingOption, quantity: 1, email: "ship@example.com");
        var order = invoice.Orders!.First();
        order.Status.ShouldBe(OrderStatus.AwaitingStock);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            _shipmentService.CreateShipmentsFromOrderAsync(new CreateShipmentsParameters
            {
                OrderId = order.Id,
                ShippingAddress = invoice.ShippingAddress
            }));
        ex.Message.ShouldContain("Awaiting Stock");

        // Also verify OrderStatus.OnHold is blocked
        await _invoiceService.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = order.Id,
            NewStatus = OrderStatus.OnHold
        });
        var holdEx = await Should.ThrowAsync<InvalidOperationException>(() =>
            _shipmentService.CreateShipmentsFromOrderAsync(new CreateShipmentsParameters
            {
                OrderId = order.Id,
                ShippingAddress = invoice.ShippingAddress
            }));
        holdEx.Message.ShouldContain("On Hold");
    }

    [Fact]
    public async Task P1_09_P1_10_CloneRecordsActorName_AndBackfillHandlesCaseInsensitiveKeys()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Goods", "goods");
        var warehouse = builder.CreateWarehouse("Main", "US");
        await builder.SaveChangesAsync();

        var created = await _productService.CreateProductRoot(new CreateProductRootDto
        {
            RootName = "Actor Clone Item",
            TaxGroupId = taxGroup.Id,
            ProductTypeId = productType.Id,
            WarehouseIds = [warehouse.Id],
            DefaultVariant = new CreateVariantDto
            {
                Sku = "ACT-1",
                Price = 30m,
                CostOfGoods = 10m,
                TrackStock = true,
                InitialStock = 12
            }
        });
        var sourceId = created.ResultObject!.Id;

        var clone = await _catalogOpsService.CloneProductAsync(new CloneProductParameters
        {
            SourceProductRootId = sourceId,
            NewRootName = "Actor Clone Item v2",
            SkuSuffix = "-COPY",
            ZeroStock = false,
            ActorName = "Jane Merchandiser"
        });
        clone.Success.ShouldBeTrue();
        var clonedDetail = await _productService.GetProductRootWithDetails(clone.ResultObject!.Id);
        var movements = await _warehouseService.GetInventoryMovementsAsync(new InventoryMovementQueryParameters
        {
            ProductId = clonedDetail!.Variants[0].Id
        });
        movements.Items.ShouldContain(m => m.ActorName == "Jane Merchandiser" && m.ProductRootId == clone.ResultObject.Id);

        // P1-10: lowercase extended data keys backfill cleanly
        var lowerRoot = builder.CreateProductRoot("Lowercase Legacy", taxGroup, productType);
        lowerRoot.ExtendedData["vendor"] = "Lowercase Brand";
        lowerRoot.ExtendedData["tags"] = "alpha, beta";
        var lowerProd = builder.CreateProduct("Lowercase Legacy", lowerRoot);
        lowerProd.Sku = "LOW-1";
        await builder.SaveChangesAsync();

        var backfilled = await _catalogOpsService.BackfillVendorAndTagsFromExtendedDataAsync();
        backfilled.ShouldBe(1);
        var after = await _productService.GetProductRootWithDetails(lowerRoot.Id);
        after!.Vendor.ShouldBe("Lowercase Brand");
        after.Tags.ShouldContain("alpha");
        after.Tags.ShouldContain("beta");
    }

    [Fact]
    public async Task P2_01_P2_02_CrossLocationStatusPartitioning_AndDisablingTrackStockPromotesAwaitingOrders()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "US");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        builder.AddServiceRegion(warehouse, "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 0m);
        var productType = builder.CreateProductType("Goods", "goods");

        // 1. Out of stock (no backorder)
        var oosRoot = builder.CreateProductRoot("OOS Item", taxGroup, productType);
        var oosProd = builder.CreateProduct("OOS Item", oosRoot);
        oosProd.Sku = "P2-OOS";
        builder.CreateProductWarehouse(oosProd, warehouse, stock: 0, trackStock: true);

        // 2. Backorder Open (0 stock, AllowBackorder = true, 0 backordered units)
        var openRoot = builder.CreateProductRoot("Backorder Open Item", taxGroup, productType);
        var openProd = builder.CreateProduct("Backorder Open Item", openRoot);
        openProd.Sku = "P2-OPEN";
        var openPw = builder.CreateProductWarehouse(openProd, warehouse, stock: 0, trackStock: true);
        openPw.AllowBackorder = true;

        // 3. Backordered (0 stock, AllowBackorder = true, 2 backordered units on paid order)
        var boRoot = builder.CreateProductRoot("Backordered Item", taxGroup, productType);
        builder.AddWarehouseToProductRoot(boRoot, warehouse, 1);
        var boProd = builder.CreateProduct("Backordered Item", boRoot, price: 15m);
        boProd.Sku = "P2-BO";
        var boPw = builder.CreateProductWarehouse(boProd, warehouse, stock: 0, trackStock: true);
        boPw.AllowBackorder = true;
        await builder.SaveChangesAsync();

        var boInvoice = await CreateBackorderInvoiceAsync(boProd, shippingOption, quantity: 2, email: "track@example.com");
        await RecordFullPaymentAsync(boInvoice, "txn-track-1");
        var boOrderId = boInvoice.Orders!.First().Id;

        var oosRows = await _warehouseService.GetCrossLocationInventoryPagedAsync(new CrossLocationInventoryQueryParameters { StockStatus = "out-of-stock" });
        oosRows.Items.Select(i => i.Sku).ShouldBe(["P2-OOS"]);
        oosRows.Items[0].IsLowStock.ShouldBeFalse();

        var openRows = await _warehouseService.GetCrossLocationInventoryPagedAsync(new CrossLocationInventoryQueryParameters { StockStatus = "backorder-open" });
        openRows.Items.Select(i => i.Sku).ShouldBe(["P2-OPEN"]);
        openRows.Items[0].StockStatus.ShouldBe("BackorderOpen");

        var boRows = await _warehouseService.GetCrossLocationInventoryPagedAsync(new CrossLocationInventoryQueryParameters { StockStatus = "backordered" });
        boRows.Items.Select(i => i.Sku).ShouldBe(["P2-BO"]);

        // P2-02: Disabling TrackStock on boProd promotes the paid AwaitingStock order immediately
        var updateRes = await _productService.UpdateVariant(boRoot.Id, boProd.Id, new UpdateVariantDto
        {
            WarehouseStock =
            [
                new UpdateWarehouseStockDto
                {
                    WarehouseId = warehouse.Id,
                    Stock = 0,
                    TrackStock = false,
                    AllowBackorder = true
                }
            ]
        });
        updateRes.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.FindAsync(boOrderId))!.Status.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    [Fact]
    public void P2_06_P3_01_LineItemDisplayLocalizesByCulture_AndAwaitingStockCssClassMatchesStylesheet()
    {
        OrderStatus.AwaitingStock.ToCssClass().ShouldBe("awaiting");

        var lineItem = new LineItem
        {
            Sku = "PRE-DE",
            Name = "Vorbestellung",
            ExtendedData = new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.IsBackorder] = true,
                [Constants.ExtendedDataKeys.IsPreOrder] = true,
                [Constants.ExtendedDataKeys.ExpectedReleaseDateUtc] = "2027-06-01T00:00:00Z"
            }
        };

        var deNote = lineItem.GetBackorderOrPreOrderNote(CultureInfo.GetCultureInfo("de-DE"));
        deNote.ShouldNotBeNull();
        deNote.ShouldContain("Vorbestellung");
        deNote.ShouldContain("2027");
    }

    #endregion

    private StorefrontContextService CreateStorefrontContextService() =>
        new(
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
            _fixture.GetService<IShippingOptionEligibilityService>(),
            productBundleService: _productBundleService);

    private async Task RecordFullPaymentAsync(Invoice invoice, string transactionId)
    {
        var payRes = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = transactionId,
            Amount = invoice.Total
        });
        payRes.Success.ShouldBeTrue(string.Join("; ", payRes.Messages.Select(m => m.Message)));
    }

    private async Task<Invoice> CreateMultiItemBackorderInvoiceAsync(
        IReadOnlyList<(Product Variant, int Quantity)> items,
        Core.Shipping.Models.ShippingOption shippingOption,
        string email)
    {
        var basket = _checkoutService.CreateBasket("USD", "$");
        foreach (var (variant, qty) in items)
        {
            var lineItem = _checkoutService.CreateLineItem(variant, qty);
            await _checkoutService.AddToBasketAsync(basket, lineItem, "US");
        }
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
