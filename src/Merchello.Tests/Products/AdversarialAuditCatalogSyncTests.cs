using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Merchello.Core;
using Constants = Merchello.Core.Constants;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.BackInStock.Factories;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.BackInStock.Services;
using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.BackInStock.Services.Parameters;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Email;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Localization.Models;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.ProductFeeds.Factories;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Search.Services.Parameters;
using Merchello.Core.Seo.Models;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Seo.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Umbraco.Cms.Web.Common.Security;
using Xunit;

namespace Merchello.Tests.Products;

[Collection("Integration Tests")]
public class AdversarialAuditCatalogSyncTests : IClassFixture<ServiceTestFixture>
{
    private static readonly JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly XNamespace SitemapNs = "http://www.sitemaps.org/schemas/sitemap/0.9";

    private const string OrdersHeader =
        "Name,Email,Created at,Financial Status,Paid at,Fulfillment Status,Fulfilled at,Cancelled at,Currency,Subtotal,Shipping,Taxes,Total,Discount Code,Discount Amount,Refunded Amount,Outstanding Balance,Payment Method,Shipping Method,Tracking Number,Tracking Company,Tracking URL,Lineitem quantity,Lineitem name,Lineitem price,Lineitem sku,Lineitem taxable,Billing Name,Billing Address1,Billing City,Billing Country,Billing Zip\n";

    private readonly ServiceTestFixture _fixture;

    public AdversarialAuditCatalogSyncTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    #region 1. Backorder & Waitlist Fixes

    [Fact]
    public async Task DraftOrder_ConvertToInvoice_BackorderedLineSetsAwaitingStockAndStampsIsBackorder()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Primary Warehouse", "US");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 10m);
        var customer = builder.CreateCustomer("backorder-draft@example.com");
        var root = builder.CreateProductRoot("Custom Espresso Machine");
        var variant = builder.CreateProduct("Custom Espresso Machine - Steel", root, price: 400m);
        variant.Sku = "ESP-BACK-01";
        builder.AddWarehouseToProductRoot(root, warehouse);
        var pw = builder.CreateProductWarehouse(variant, warehouse, stock: 0, trackStock: true);
        pw.AllowBackorder = true;
        pw.BackorderLimit = 10;
        await builder.SaveChangesAsync();

        var createRes = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            BillingAddress = new AddressDto
            {
                Name = "Ada Buyer",
                AddressOne = "100 Main St",
                TownCity = "Austin",
                PostalCode = "78701",
                CountryCode = "US",
                Email = customer.Email
            },
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = shippingOption.Id,
            ShippingAmount = 10m,
            ReserveInventory = true,
            ReserveInventoryMinutes = 60,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = variant.Id,
                    WarehouseId = warehouse.Id,
                    Sku = variant.Sku,
                    Name = variant.Name ?? "Custom Espresso Machine",
                    Quantity = 2,
                    UnitPrice = 400m,
                    IsTaxable = false
                }
            ]
        });

        createRes.Success.ShouldBeTrue();
        var draft = createRes.ResultObject!;
        draft.LineItems.Single().ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsBackorder, out var draftBackorderRaw).ShouldBeTrue();
        Convert.ToBoolean(draftBackorderRaw.UnwrapJsonElement()).ShouldBeTrue();

        var convertRes = await draftService.ConvertToInvoiceAsync(new ConvertDraftOrderParameters
        {
            DraftOrderId = draft.Id,
            MarkAsPaid = true
        });
        convertRes.Success.ShouldBeTrue();

        await using var db = _fixture.CreateDbContext();
        var reloaded = await db.Invoices
            .AsNoTracking()
            .Include(i => i.Orders!).ThenInclude(o => o.LineItems)
            .SingleAsync(i => i.Id == convertRes.ResultObject!.Id);

        var order = reloaded.Orders!.Single();
        order.Status.ShouldBe(OrderStatus.AwaitingStock);

        var productLine = order.LineItems!.Single(li => li.LineItemType == LineItemType.Product);
        productLine.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsBackorder, out var invoiceBackorderRaw).ShouldBeTrue();
        Convert.ToBoolean(invoiceBackorderRaw.UnwrapJsonElement()).ShouldBeTrue();
    }

    [Fact]
    public async Task BackorderPromotion_GuardsReservationDriftAndPromotesOnlySufficientFifoOrders()
    {
        var promotionService = _fixture.GetService<IBackorderPromotionService>();
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Central Warehouse", "US");
        var shippingOption = builder.CreateShippingOption("Ground", warehouse, fixedCost: 5m);
        var root = builder.CreateProductRoot("Precision Grinder");
        var variant = builder.CreateProduct("Precision Grinder - Matte", root, price: 150m);
        variant.Sku = "GRIND-01";
        builder.AddWarehouseToProductRoot(root, warehouse);
        // Stock = 5, ReservedStock = 3 (drifted below total awaiting demand of 6, while an active ReadyToFulfill order also holds 2)
        var pw = builder.CreateProductWarehouse(variant, warehouse, stock: 5, trackStock: true, reservedStock: 3);
        pw.AllowBackorder = true;

        var activeInvoice = builder.CreateInvoice("active@example.com", 300m);
        builder.CreatePayment(activeInvoice, 300m, "USD");
        var activeOrder = builder.CreateOrder(activeInvoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        builder.CreateLineItem(activeOrder, variant, variant.Name!, quantity: 2, amount: 150m);

        var inv1 = builder.CreateInvoice("fifo1@example.com", 450m);
        builder.CreatePayment(inv1, 450m, "USD");
        var order1 = builder.CreateOrder(inv1, warehouse, shippingOption, OrderStatus.AwaitingStock);
        order1.DateCreated = DateTime.UtcNow.AddHours(-2);
        builder.CreateLineItem(order1, variant, variant.Name!, quantity: 3, amount: 150m);

        var inv2 = builder.CreateInvoice("fifo2@example.com", 450m);
        builder.CreatePayment(inv2, 450m, "USD");
        var order2 = builder.CreateOrder(inv2, warehouse, shippingOption, OrderStatus.AwaitingStock);
        order2.DateCreated = DateTime.UtcNow.AddHours(-1);
        builder.CreateLineItem(order2, variant, variant.Name!, quantity: 3, amount: 150m);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var promoted = await promotionService.PromoteAwaitingStockOrdersAsync(variant.Id, warehouse.Id);
        promoted.ShouldBe(1);

        await using var db = _fixture.CreateDbContext();
        var o1 = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order1.Id);
        var o2 = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order2.Id);
        o1.Status.ShouldBe(OrderStatus.ReadyToFulfill);
        o2.Status.ShouldBe(OrderStatus.AwaitingStock);
    }

    [Fact]
    public async Task BackInStock_AllStoresScope_IteratesActiveStoresAndDeduplicatesPathPrefixInUnsubscribeUrl()
    {
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        await multiStore.EnsureDefaultStoreExistsAsync();
        var ukRes = await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Store",
            StoreKey = "uk",
            StoreCurrencyCode = "GBP",
            DefaultShippingCountry = "GB",
            Hostname = "shop.example.com",
            PathPrefix = "/uk"
        });
        ukRes.Success.ShouldBeTrue();
        var ukStore = ukRes.ResultObject!;

        // Persist WebsiteUrl with /uk prefix and enable BackInStock on UK store + email config
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var tracked = await db.MerchelloStores.FirstAsync(s => s.Id == ukStore.Id);
                tracked.StoreWebsiteUrl = "https://shop.example.com/uk";
                tracked.BackInStock = new MerchelloStoreBackInStockSettings
                {
                    Enabled = true,
                    MinimumAvailableStock = 1,
                    NotificationBatchSize = 50,
                    MaxNotificationsPerRun = 100
                };
                db.EmailConfigurations.Add(new EmailConfiguration
                {
                    Id = Guid.NewGuid(),
                    StoreId = ukStore.Id,
                    Name = "UK Restock Alert",
                    Topic = Constants.EmailTopics.InventoryBackInStock,
                    Enabled = true,
                    TemplatePath = "BackInStockNotification.cshtml",
                    ToExpression = "{{customer.email}}",
                    SubjectExpression = "{{product.name}} is back!",
                    DateCreated = DateTime.UtcNow,
                    DateModified = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }
        MerchelloStoreSettingsService.ClearRuntimeSnapshotCache();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("UK Warehouse", "GB");
        var root = builder.CreateProductRoot("Rain Parka");
        root.RootUrl = "rain-parka";
        var variant = builder.CreateProduct("Rain Parka - Olive", root, price: 120m);
        variant.Sku = "PARKA-UK-1";
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(variant, warehouse, stock: 0, trackStock: true);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var published = new List<BackInStockNotification>();
        var notifMock = new Mock<IMerchelloNotificationPublisher>();
        notifMock
            .Setup(p => p.PublishAsync(It.IsAny<BackInStockNotification>(), It.IsAny<CancellationToken>()))
            .Callback((BackInStockNotification n, CancellationToken _) =>
            {
                n.State["EmailsQueued"] = 1;
                published.Add(n);
            })
            .Returns(Task.CompletedTask);

        var passThroughStoreCache = new Mock<ICacheService>();
        passThroughStoreCache
            .Setup(c => c.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<MerchelloStore?>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<MerchelloStore?>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));

        var realStoreSettingsService = new MerchelloStoreSettingsService(
            scopeProvider,
            passThroughStoreCache.Object,
            _fixture.GetService<IOptionsMonitor<MerchelloSettings>>(),
            Mock.Of<IOptionsMonitor<CheckoutSettings>>(o => o.CurrentValue == new CheckoutSettings()),
            Mock.Of<IOptionsMonitor<AbandonedCheckoutSettings>>(o => o.CurrentValue == new AbandonedCheckoutSettings()),
            Mock.Of<IOptionsMonitor<InvoiceReminderSettings>>(o => o.CurrentValue == new InvoiceReminderSettings()),
            Mock.Of<IOptionsMonitor<EmailSettings>>(o => o.CurrentValue == new EmailSettings()),
            new HttpContextAccessor(),
            Mock.Of<IMediaUrlResolver>(),
            NullLogger<MerchelloStoreSettingsService>.Instance,
            storeContext: storeContext);

        var backInStock = new BackInStockService(
            scopeProvider,
            _fixture.GetService<BackInStockSubscriptionFactory>(),
            realStoreSettingsService,
            notifMock.Object,
            _fixture.GetService<ICurrencyService>(),
            new EphemeralDataProtectionProvider(),
            NullLogger<BackInStockService>.Instance,
            storeContext: storeContext,
            multiStoreService: multiStore);

        // Subscribe inside UK store scope while out of stock
        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            var subRes = await backInStock.SubscribeAsync(new SubscribeBackInStockParameters
            {
                ProductId = variant.Id,
                Email = "uk-shopper@example.com"
            });
            subRes.Success.ShouldBeTrue();
        }

        // Restock variant
        using (var restockScope = scopeProvider.CreateScope())
        {
            await restockScope.ExecuteWriteWithContextAsync(async db =>
            {
                var pw = await db.ProductWarehouses.SingleAsync(x => x.ProductId == variant.Id && x.WarehouseId == warehouse.Id);
                pw.Stock = 10;
                await db.SaveChangesAsync();
                return true;
            });
            restockScope.Complete();
        }

        // Process notifications from All-Stores scope -> must iterate UK store and build deduped unsubscribe URL
        int totalNotified;
        using (storeContext.BeginAllStoresScope())
        {
            totalNotified = await backInStock.ProcessRestockNotificationsAsync();
        }

        totalNotified.ShouldBe(1);
        published.Count.ShouldBe(1);
        published[0].StoreId.ShouldBe(ukStore.Id);
        published[0].UnsubscribeUrl.ShouldStartWith("https://shop.example.com/uk/waitlist/unsubscribe?token=");
        published[0].UnsubscribeUrl.ShouldNotContain("/uk/uk/");
        published[0].ProductUrl.ShouldNotContain("/uk/uk/");
    }

    #endregion

    #region 2. Catalog Ops — Bulk Edit, Cloning & ProductService

    [Fact]
    public async Task BulkEdit_DeduplicatesOverlap_EnforcesSaleInvariant_AndClearsSchedulesWhenActivating()
    {
        var catalogOps = _fixture.GetService<IProductCatalogOpsService>();
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "US");
        var collection = builder.CreateProductCollection("Featured");
        var root = builder.CreateProductRoot("Linen Shirt");
        root.Status = ProductStatus.Archived;
        root.PublishAtUtc = DateTime.UtcNow.AddDays(5);
        root.UnpublishAtUtc = DateTime.UtcNow.AddDays(-1);
        var variant = builder.CreateProduct("Linen Shirt - White", root, price: 50m);
        variant.Sku = "LINEN-WHT";
        variant.OnSale = true;
        variant.PreviousPrice = 80m;
        variant.SaleStartUtc = DateTime.UtcNow.AddHours(-2);
        variant.SaleEndUtc = DateTime.UtcNow.AddDays(2);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(variant, warehouse, stock: 10);
        await builder.SaveChangesAsync();

        // Preserve existing ProductRootCollection metadata
        _fixture.DbContext.ProductRootCollections.Add(new ProductRootCollection
        {
            ProductRootId = root.Id,
            CollectionId = collection.Id,
            SortOrder = 7,
            IsAutomatic = true
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. Overlapping Add/Remove sets + price increase above PreviousPrice + Status = Active
        var editRes = await catalogOps.BulkEditProductsAsync(new BulkEditProductsParameters
        {
            Request = new BulkEditProductsDto
            {
                ProductRootIds = [root.Id],
                Status = ProductStatus.Active,
                AddTags = ["Summer"],
                RemoveTags = ["summer"],
                AddCollectionIds = [collection.Id],
                RemoveCollectionIds = [collection.Id],
                AddWarehouseIds = [warehouse.Id],
                RemoveWarehouseIds = [warehouse.Id],
                PriceAdjustment = new BulkPriceAdjustmentDto
                {
                    Mode = BulkPriceAdjustmentMode.SetFixed,
                    Value = 100m // exceeds PreviousPrice (80m) -> must reset OnSale + sale dates
                }
            }
        });

        editRes.Success.ShouldBeTrue();

        await using (var db = _fixture.CreateDbContext())
        {
            var reloadedRoot = await db.RootProducts
                .AsNoTracking()
                .Include(r => r.Products)
                .Include(r => r.ProductRootTags).ThenInclude(t => t.ProductTag)
                .Include(r => r.ProductRootCollections)
                .Include(r => r.ProductRootWarehouses)
                .SingleAsync(r => r.Id == root.Id);

            reloadedRoot.Status.ShouldBe(ProductStatus.Active);
            reloadedRoot.PublishAtUtc.ShouldBeNull();
            reloadedRoot.UnpublishAtUtc.ShouldBeNull();
            reloadedRoot.ProductRootTags.Select(t => t.ProductTag.Name).ShouldContain("Summer");
            reloadedRoot.ProductRootCollections.Single(c => c.CollectionId == collection.Id).SortOrder.ShouldBe(7);
            reloadedRoot.ProductRootCollections.Single(c => c.CollectionId == collection.Id).IsAutomatic.ShouldBeTrue();
            reloadedRoot.ProductRootWarehouses.ShouldContain(w => w.WarehouseId == warehouse.Id);

            var reloadedVariant = reloadedRoot.Products.Single();
            reloadedVariant.Price.ShouldBe(100m);
            reloadedVariant.OnSale.ShouldBeFalse();
            reloadedVariant.SaleStartUtc.ShouldBeNull();
            reloadedVariant.SaleEndUtc.ShouldBeNull();
        }

        // 2. CompareAtPrice Clear always sets OnSale = false
        await using (var db = _fixture.CreateDbContext())
        {
            var trackedVariant = await db.Products.SingleAsync(p => p.Id == variant.Id);
            trackedVariant.PreviousPrice = 140m;
            trackedVariant.OnSale = true;
            await db.SaveChangesAsync();
        }

        var clearCompareRes = await catalogOps.BulkEditProductsAsync(new BulkEditProductsParameters
        {
            Request = new BulkEditProductsDto
            {
                ProductRootIds = [root.Id],
                CompareAtPriceAdjustment = new BulkCompareAtPriceAdjustmentDto
                {
                    Mode = BulkCompareAtPriceMode.Clear
                }
            }
        });
        clearCompareRes.Success.ShouldBeTrue();

        await using (var db = _fixture.CreateDbContext())
        {
            var reloadedVariant = await db.Products.AsNoTracking().SingleAsync(p => p.Id == variant.Id);
            reloadedVariant.PreviousPrice.ShouldBeNull();
            reloadedVariant.OnSale.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task CloneProduct_DerivesSingleVariantSlugFromUniqueRootSlug_SyncsStock_AndHonorsRestrictedAllStores()
    {
        var catalogOps = _fixture.GetService<IProductCatalogOpsService>();
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();

        await multiStore.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStore.GetDefaultStoreAsync())!;
        var storeB = (await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "EU Store",
            StoreKey = "eu",
            StoreCurrencyCode = "EUR",
            DefaultShippingCountry = "DE"
        })).ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "US");
        var root = builder.CreateProductRoot("Classic Tee");
        root.RootUrl = "classic-tee";
        var variant = builder.CreateProduct("Classic Tee", root, price: 30m, isDefault: true);
        variant.Sku = "TEE-01";
        variant.Url = "classic-tee";
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(variant, warehouse, stock: 12, trackStock: true);
        await builder.SaveChangesAsync();

        await multiStore.SetStoreProductsAsync(defaultStore.Id, restrictCatalogToAssignedProducts: true, [root.Id]);
        await multiStore.SetStoreProductsAsync(storeB.Id, restrictCatalogToAssignedProducts: true, [root.Id]);
        _fixture.DbContext.ChangeTracker.Clear();

        // First clone with ZeroStock = false in default store
        var clone1Res = await catalogOps.CloneProductAsync(new CloneProductParameters
        {
            SourceProductRootId = root.Id,
            NewRootName = "Classic Tee Copy",
            ZeroStock = false
        });
        clone1Res.Success.ShouldBeTrue();
        var clone1 = clone1Res.ResultObject!;
        clone1.Products.Single().Url.ShouldBe(clone1.RootUrl);
        clone1.Products.Single().ProductWarehouses.Single().Stock.ShouldBe(12);

        // Second clone with identical name in restricted AllStoresScope (allowed only storeB)
        ProductRoot clone2;
        using (storeContext.BeginAllStoresScope())
        {
            storeContext.SetAllowedStores([storeB.Id], includesDefaultStore: false);
            var clone2Res = await catalogOps.CloneProductAsync(new CloneProductParameters
            {
                SourceProductRootId = root.Id,
                NewRootName = "Classic Tee Copy",
                ZeroStock = false
            });
            clone2Res.Success.ShouldBeTrue();
            clone2 = clone2Res.ResultObject!;
        }

        clone2.RootUrl.ShouldNotBe(clone1.RootUrl);
        clone2.Products.Single().Url.ShouldBe(clone2.RootUrl);
        var assignedStores = await multiStore.GetProductStoreIdsAsync(clone2.Id);
        assignedStores.ShouldBe([storeB.Id]);
    }

    [Fact]
    public async Task ProductService_EffectiveSalePricing_FiltersAndCalculatesPublishedCollectionPriceRange()
    {
        var productService = _fixture.GetService<IProductService>();
        var builder = _fixture.CreateDataBuilder();
        var collection = builder.CreateProductCollection("Seasonal");

        // Product A: active sale 100 (PreviousPrice 120, active window) -> effective price 100
        var rootA = builder.CreateProductRoot("Active Sale Coat");
        rootA.Status = ProductStatus.Active;
        var varA = builder.CreateProduct("Active Sale Coat", rootA, price: 100m, isDefault: true);
        varA.OnSale = true;
        varA.PreviousPrice = 120m;
        varA.SaleStartUtc = DateTime.UtcNow.AddHours(-1);
        varA.SaleEndUtc = DateTime.UtcNow.AddHours(2);

        // Product B: EXPIRED sale (Price 40, PreviousPrice 90, SaleEndUtc in past) -> effective price reverts to 90!
        var rootB = builder.CreateProductRoot("Expired Sale Jacket");
        rootB.Status = ProductStatus.Active;
        var varB = builder.CreateProduct("Expired Sale Jacket", rootB, price: 40m, isDefault: true);
        varB.OnSale = true;
        varB.PreviousPrice = 90m;
        varB.SaleStartUtc = DateTime.UtcNow.AddDays(-5);
        varB.SaleEndUtc = DateTime.UtcNow.AddHours(-2);

        // Product C: future-scheduled (PublishAtUtc in future, price 5) -> must be excluded from published range!
        var rootC = builder.CreateProductRoot("Future Scheduled Scarf");
        rootC.Status = ProductStatus.Active;
        rootC.PublishAtUtc = DateTime.UtcNow.AddDays(3);
        builder.CreateProduct("Future Scheduled Scarf", rootC, price: 5m, isDefault: true);

        await builder.SaveChangesAsync();

        _fixture.DbContext.ProductRootCollections.AddRange(
            new ProductRootCollection { ProductRootId = rootA.Id, CollectionId = collection.Id },
            new ProductRootCollection { ProductRootId = rootB.Id, CollectionId = collection.Id },
            new ProductRootCollection { ProductRootId = rootC.Id, CollectionId = collection.Id });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var (minPrice, maxPrice) = await productService.GetPriceRangeForCollection(collection.Id);
        minPrice.ShouldBe(90m);
        maxPrice.ShouldBe(100m);

        var underFifty = await productService.QueryProducts(new ProductQueryParameters
        {
            CollectionIds = [collection.Id],
            MaxPrice = 50m
        });
        underFifty.Items.Select(p => p.Id).ShouldNotContain(varB.Id);

        var aroundNinety = await productService.QueryProducts(new ProductQueryParameters
        {
            CollectionIds = [collection.Id],
            MinPrice = 85m,
            MaxPrice = 95m
        });
        aroundNinety.Items.Select(p => p.Id).ShouldContain(varB.Id);
    }

    #endregion

    #region 3. Scheduled Sales Startup Reconciliation

    [Fact]
    public async Task ProductPublishingScheduleJob_StartupTickReconcilesStaleExpiredSalesOlderThan60Minutes()
    {
        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Flash Sale Lamp");
        root.Status = ProductStatus.Active;
        var variant = builder.CreateProduct("Flash Sale Lamp", root, price: 60m, isDefault: true);
        variant.OnSale = true;
        variant.PreviousPrice = 100m;
        variant.SaleStartUtc = DateTime.UtcNow.AddDays(-2);
        variant.SaleEndUtc = DateTime.UtcNow.AddHours(-3); // expired > 60 min ago
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var indexedRootIds = new List<Guid>();
        var searchMgrMock = new Mock<IProductSearchService>();
        searchMgrMock
            .Setup(m => m.IndexProductAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback((Guid id, CancellationToken _) => indexedRootIds.Add(id))
            .Returns(Task.CompletedTask);

        var serviceProviderMock = new Mock<IServiceProvider>();
        serviceProviderMock
            .Setup(sp => sp.GetService(typeof(IEFCoreScopeProvider<MerchelloDbContext>)))
            .Returns(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>());
        serviceProviderMock
            .Setup(sp => sp.GetService(typeof(ICacheService)))
            .Returns(_fixture.GetService<ICacheService>());
        serviceProviderMock
            .Setup(sp => sp.GetService(typeof(IMerchelloNotificationPublisher)))
            .Returns(_fixture.GetService<IMerchelloNotificationPublisher>());
        serviceProviderMock
            .Setup(sp => sp.GetService(typeof(IStoreContext)))
            .Returns(_fixture.GetService<IStoreContext>());
        serviceProviderMock
            .Setup(sp => sp.GetService(typeof(IProductSearchService)))
            .Returns(searchMgrMock.Object);

        var serviceScopeMock = new Mock<IServiceScope>();
        serviceScopeMock.SetupGet(s => s.ServiceProvider).Returns(serviceProviderMock.Object);
        var scopeFactoryMock = new Mock<IServiceScopeFactory>();
        scopeFactoryMock.Setup(f => f.CreateScope()).Returns(serviceScopeMock.Object);

        using var job = new ProductPublishingScheduleJob(
            scopeFactoryMock.Object,
            Mock.Of<IRuntimeState>(r => r.Level == RuntimeLevel.Run),
            Mock.Of<IServerRoleAccessor>(s => s.CurrentServerRole == ServerRole.Single),
            Mock.Of<ISeedDataInstallationState>(s => s.IsInstalling == false),
            NullLogger<ProductPublishingScheduleJob>.Instance);

        // First tick after startup reconciles expired scheduled sales even > 60 min old
        await job.ProcessScheduledTransitionsAsync();
        indexedRootIds.ShouldContain(root.Id);

        // Second idle tick does not redundantly re-index
        indexedRootIds.Clear();
        await job.ProcessScheduledTransitionsAsync();
        indexedRootIds.ShouldBeEmpty();
    }

    #endregion

    #region 4. Product SEO, Sitemap & Multi-Store Dismiss Isolation

    [Fact]
    public async Task UrlRedirectService_MultiStoreDismissIsolation_KeepsZeroAuto301sAndHidesSentinel()
    {
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var urlRedirectService = _fixture.GetService<IUrlRedirectService>();
        var productService = _fixture.GetService<IProductService>();

        await multiStore.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStore.GetDefaultStoreAsync())!;
        var storeB = (await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b",
            StoreCurrencyCode = "EUR",
            DefaultShippingCountry = "DE"
        })).ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Canvas Tote");
        root.RootUrl = "canvas-tote-v1";
        root.Status = ProductStatus.Active;
        builder.CreateProduct("Canvas Tote", root, price: 45m, isDefault: true);
        await builder.SaveChangesAsync();
        await multiStore.SetStoreProductsAsync(defaultStore.Id, restrictCatalogToAssignedProducts: true, [root.Id]);
        await multiStore.SetStoreProductsAsync(storeB.Id, restrictCatalogToAssignedProducts: true, [root.Id]);
        _fixture.DbContext.ChangeTracker.Clear();

        // Rename product slug -> records history with ZERO automatic 301s
        var updateRes = await productService.UpdateProductRoot(root.Id, new UpdateProductRootDto
        {
            RootUrl = "canvas-tote-v2"
        });
        updateRes.Success.ShouldBeTrue();

        Guid historyId;
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            var historyB = await urlRedirectService.GetProductUrlHistoryAsync(new GetProductUrlHistoryParameters
            {
                ProductRootId = root.Id
            });
            historyB.Count.ShouldBe(1);
            historyB[0].Resolution.ShouldBe(ProductUrlChangeResolution.Pending);
            historyId = historyB[0].Id;

            var dismissRes = await urlRedirectService.DismissProductUrlChangeAsync(new DismissProductUrlChangeParameters
            {
                HistoryId = historyId,
                ResolvedBy = "store-b-editor"
            });
            dismissRes.Success.ShouldBeTrue();
            dismissRes.ResultObject.ShouldBe(1);

            // Store B sees Dismissed, zero active redirects, and null runtime redirect lookup
            var afterB = await urlRedirectService.GetProductUrlHistoryAsync(new GetProductUrlHistoryParameters
            {
                ProductRootId = root.Id
            });
            afterB.Single().Resolution.ShouldBe(ProductUrlChangeResolution.Dismissed);

            var activeB = await urlRedirectService.QueryRedirectsAsync(new UrlRedirectQueryParameters());
            activeB.Items.ShouldBeEmpty();

            var resolvedB = await urlRedirectService.ResolveRedirectAsync(new ResolveUrlRedirectParameters
            {
                Path = "/canvas-tote-v1"
            });
            resolvedB.ShouldBeNull();
        }

        // Default store MUST still see the history item as Pending!
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            var historyDefault = await urlRedirectService.GetProductUrlHistoryAsync(new GetProductUrlHistoryParameters
            {
                ProductRootId = root.Id
            });
            historyDefault.Single().Resolution.ShouldBe(ProductUrlChangeResolution.Pending);
        }
    }

    [Fact]
    public async Task ProductSitemapService_MultiRegionSameLanguageCultures_DisambiguatesWithBcp47Prefixes()
    {
        var sitemapService = _fixture.GetService<IProductSitemapService>();
        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Winter Coat");
        root.RootUrl = "winter-coat";
        root.Status = ProductStatus.Active;
        builder.CreateProduct("Winter Coat - M", root, price: 150m, isDefault: true);

        _fixture.DbContext.ProductRootTranslations.AddRange(
            new ProductRootTranslation
            {
                ProductRootId = root.Id,
                Culture = "fr-FR",
                RootName = "Manteau France",
                RootUrl = "manteau-fr",
                DateUpdatedUtc = DateTime.UtcNow
            },
            new ProductRootTranslation
            {
                ProductRootId = root.Id,
                Culture = "fr-CA",
                RootName = "Manteau Canada",
                RootUrl = "manteau-ca",
                DateUpdatedUtc = DateTime.UtcNow
            },
            new ProductRootTranslation
            {
                ProductRootId = root.Id,
                Culture = "da-DK",
                RootName = "Vinterfrakke",
                RootUrl = "vinterfrakke",
                DateUpdatedUtc = DateTime.UtcNow
            });

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var sitemap = await sitemapService.GetSitemapAsync(new GetProductSitemapParameters
        {
            RequestBaseUrl = "https://shop.example.com"
        });
        sitemap.ShouldNotBeNull();

        var doc = XDocument.Parse(sitemap!.Xml);
        var locs = doc.Descendants(SitemapNs + "loc").Select(x => x.Value).ToList();

        locs.ShouldContain(u => u.EndsWith("/fr-fr/manteau-fr", StringComparison.OrdinalIgnoreCase));
        locs.ShouldContain(u => u.EndsWith("/fr-ca/manteau-ca", StringComparison.OrdinalIgnoreCase));
        locs.ShouldContain(u => u.EndsWith("/da/vinterfrakke", StringComparison.OrdinalIgnoreCase));
    }

    #endregion

    #region 5. Search, Sale Date Formatting & Social Product Feeds

    [Fact]
    public async Task Search_MixedTrackedUntrackedAvailability_InvalidSalePriceGuard_LuceneRebuild_AndGlobalSearchNoGuids()
    {
        var builder = _fixture.CreateDataBuilder();
        var whTracked = builder.CreateWarehouse("Tracked WH", "US");
        var whUntracked = builder.CreateWarehouse("Untracked WH", "US");

        var root = builder.CreateProductRoot("Hybrid Stock Tent");
        root.Status = ProductStatus.Active;
        var variant = builder.CreateProduct("Hybrid Stock Tent - 2P", root, price: 80m, isDefault: true);
        variant.Sku = "TENT-HYB-1";
        variant.OnSale = true;
        variant.PreviousPrice = 60m; // invalid sale (PreviousPrice <= Price) -> effective price is 80m, NOT 60m
        builder.AddWarehouseToProductRoot(root, whTracked);
        builder.AddWarehouseToProductRoot(root, whUntracked);
        builder.CreateProductWarehouse(variant, whTracked, stock: 0, trackStock: true);
        builder.CreateProductWarehouse(variant, whUntracked, stock: 0, trackStock: false);

        // Invoice with empty InvoiceNumber so BackofficeGlobalSearch fallback is exercised
        var customer = builder.CreateCustomer("noguid@example.com", "Nora", "Reed");
        var invoice = builder.CreateInvoice(customer.Email, 120m, customer);
        invoice.InvoiceNumber = string.Empty;
        invoice.BillingAddress.Name = "Nora Reed";
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        // 1. DatabaseSearchProvider: mixed tracked(0) + untracked warehouse counts as InStockOnly = true
        var dbProvider = new DatabaseSearchProvider(scopeProvider);
        var inStockRes = await dbProvider.SearchAsync(new SearchQuery
        {
            Query = "Hybrid Stock Tent",
            InStockOnly = true
        });
        inStockRes.Hits.Select(i => i.ProductRootId).ShouldContain(root.Id);

        // Invalid sale (PreviousPrice 60 < Price 80) must NOT match MaxPrice = 70
        var maxPriceRes = await dbProvider.SearchAsync(new SearchQuery
        {
            Query = "Hybrid Stock Tent",
            MaxPrice = 70m
        });
        maxPriceRes.Hits.ShouldBeEmpty();

        // 2. LuceneSearchProvider rebuild + incremental remove/index stays consistent
        using var lucene = new LuceneSearchProvider(scopeProvider);
        await lucene.RebuildIndexAsync();
        var beforeRemove = await lucene.SearchAsync(new SearchQuery { Query = "Hybrid Stock Tent" });
        beforeRemove.Hits.Select(i => i.ProductRootId).ShouldContain(root.Id);
        await lucene.RemoveProductAsync(root.Id);
        var afterRemove = await lucene.SearchAsync(new SearchQuery { Query = "Hybrid Stock Tent" });
        afterRemove.Hits.ShouldBeEmpty();
        await lucene.IndexProductAsync(root.Id);
        var afterReindex = await lucene.SearchAsync(new SearchQuery { Query = "Hybrid Stock Tent" });
        afterReindex.Hits.Select(i => i.ProductRootId).ShouldContain(root.Id);

        // 3. BackofficeGlobalSearchService: no raw GUID prefix fallback on order titles
        var globalSearch = _fixture.GetService<IBackofficeGlobalSearchService>();
        var orderHits = await globalSearch.SearchAsync(new BackofficeGlobalSearchParameters
        {
            Query = "Nora Reed",
            CanSearchOrders = true
        });
        orderHits.Items.ShouldNotBeEmpty();
        var guidPrefix = invoice.Id.ToString("N")[..8];
        orderHits.Items.ShouldAllBe(i => !i.Name.Contains(guidPrefix, StringComparison.OrdinalIgnoreCase));

        // 4. FormatSalePriceEffectiveDate: Unspecified treated as UTC and end <= start returns null
        var unspecStart = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Unspecified);
        var unspecEnd = new DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Unspecified);
        var midSaleUtc = new DateTime(2026, 6, 5, 12, 0, 0, DateTimeKind.Utc);
        ProductSalePricingExtensions.FormatSalePriceEffectiveDate(true, 60m, 100m, unspecStart, unspecEnd, midSaleUtc)
            .ShouldBe("2026-06-01T12:00:00Z/2026-06-10T12:00:00Z");
        ProductSalePricingExtensions.FormatSalePriceEffectiveDate(true, 60m, 100m, unspecEnd, unspecStart, midSaleUtc)
            .ShouldBeNull();
        ProductSalePricingExtensions.FormatSalePriceEffectiveDate(true, 60m, 100m, unspecStart, unspecStart, unspecStart)
            .ShouldBeNull();
    }

    [Fact]
    public async Task ProductFeeds_PreorderBackorderAvailability_ExcludeOutOfStock_MediaOriginRoot_AndSampleProducts()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Zero Tax", 0m);
        var warehouse = builder.CreateWarehouse("UK WH", "GB");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "GB", IsExcluded = false }]);
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        shippingOption.ProviderKey = "flat-rate";

        var root = builder.CreateProductRoot("Limited Vinyl LP", taxGroup);
        root.RootUrl = "limited-vinyl";
        root.Status = ProductStatus.Active;
        var releaseUtc = new DateTime(2026, 11, 15, 10, 0, 0, DateTimeKind.Utc);

        var preorderVar = builder.CreateProduct("LP - Preorder Edition", root, price: 35m, isDefault: true);
        preorderVar.Sku = "VINYL-PRE";
        preorderVar.IsPreOrder = true;
        preorderVar.ExpectedReleaseDateUtc = releaseUtc;
        preorderVar.Url = "https://shop.example.com/uk/limited-vinyl";
        preorderVar.Images = ["https://shop.example.com/media/cover.jpg"];

        var backorderVar = builder.CreateProduct("LP - Backorder Edition", root, price: 35m, isDefault: false);
        backorderVar.Sku = "VINYL-BACK";
        backorderVar.Url = "https://shop.example.com/uk/limited-vinyl-back";
        backorderVar.Images = ["https://shop.example.com/media/cover2.jpg"];

        var oosVar = builder.CreateProduct("LP - Sold Out", root, price: 35m, isDefault: false);
        oosVar.Sku = "VINYL-OOS";
        oosVar.Url = "https://shop.example.com/uk/limited-vinyl-oos";
        oosVar.Images = ["https://shop.example.com/media/cover3.jpg"];

        builder.AddWarehouseToProductRoot(root, warehouse);
        var pwPre = builder.CreateProductWarehouse(preorderVar, warehouse, stock: 5, trackStock: true);
        var pwBack = builder.CreateProductWarehouse(backorderVar, warehouse, stock: 0, trackStock: true);
        pwBack.AllowBackorder = true;
        pwBack.BackorderLimit = 20;
        builder.CreateProductWarehouse(oosVar, warehouse, stock: 0, trackStock: true);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Direct helper checks
        ProductFeedValueHelpers.ResolveAvailability(preorderVar, root, "GB", true).ShouldBe("preorder");
        ProductFeedValueHelpers.ResolveAvailability(backorderVar, root, "GB", true).ShouldBe("backorder");
        ProductFeedValueHelpers.ResolveAvailability(oosVar, root, "GB", true).ShouldBe("out_of_stock");

        // Social generator check with ExcludeOutOfStock = true, /media/ custom additional_image_link, and store prefix base URL
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0m);
        var resolverRegistryMock = new Mock<IProductFeedResolverRegistry>();
        resolverRegistryMock.Setup(x => x.GetResolvers()).Returns([]);
        resolverRegistryMock.Setup(x => x.GetResolver(It.IsAny<string>())).Returns((IProductFeedValueResolver?)null);
        var mediaResolverMock = new Mock<IProductFeedMediaUrlResolver>();
        mediaResolverMock.Setup(x => x.ResolveMediaUrl(It.IsAny<string?>())).Returns((string? v) => v);
        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var settingsWithPrefix = Options.Create(new MerchelloSettings
        {
            StoreCurrencyCode = "GBP",
            Store = new StoreSettings
            {
                Name = "UK Store",
                WebsiteUrl = "https://shop.example.com/uk"
            }
        });

        var generator = new SocialProductFeedGenerator(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IExchangeRateCache>(),
            taxServiceMock.Object,
            resolverRegistryMock.Object,
            mediaResolverMock.Object,
            _fixture.GetService<IShippingOptionEligibilityService>(),
            shippingProviderManagerMock.Object,
            _fixture.GetService<IHttpContextAccessor>(),
            _fixture.GetService<ICurrencyService>(),
            settingsWithPrefix,
            NullLogger<SocialProductFeedGenerator>.Instance);

        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "Meta UK",
            Slug = $"meta-uk-{Guid.NewGuid():N}",
            IsEnabled = true,
            Channel = Constants.ProductFeedChannels.Meta,
            Format = Constants.ProductFeedFormats.Csv,
            CountryCode = "GB",
            CurrencyCode = "GBP",
            LanguageCode = "en",
            FilterConfigJson = JsonSerializer.Serialize(new ProductFeedFilterConfig
            {
                ExcludeOutOfStock = true
            }, CamelCaseJson),
            CustomFieldsJson = JsonSerializer.Serialize(new List<ProductFeedCustomFieldConfig>
            {
                new()
                {
                    Attribute = "additional_image_link",
                    SourceType = "static",
                    StaticValue = "/media/vinyl-back-cover.jpg"
                }
            }, CamelCaseJson),
            OptionsJson = JsonSerializer.Serialize(new ProductFeedOptions(), CamelCaseJson)
        };

        var genResult = await generator.GenerateAsync(feed);
        genResult.ItemCount.ShouldBe(2); // preorder + backorder kept; out_of_stock excluded!
        genResult.Items.Select(i => i.Sku).ShouldContain("VINYL-PRE");
        genResult.Items.Select(i => i.Sku).ShouldContain("VINYL-BACK");
        genResult.Items.Select(i => i.Sku).ShouldNotContain("VINYL-OOS");
        genResult.Content.ShouldContain("2026-11-15T10:00:00Z");
        genResult.Content.ShouldContain("https://shop.example.com/media/vinyl-back-cover.jpg");
        genResult.Content.ShouldNotContain("/uk/media/vinyl-back-cover.jpg");

        // PreviewAsync populates SampleProducts with Name, Sku, and FeedId
        _fixture.DbContext.Set<ProductFeed>().Add(feed);
        await _fixture.DbContext.SaveChangesAsync();

        var feedService = new ProductFeedService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new ProductFeedFactory(),
            new SlugHelper(),
            Mock.Of<IGoogleProductFeedGenerator>(),
            Mock.Of<IGooglePromotionFeedGenerator>(),
            resolverRegistryMock.Object,
            _fixture.GetService<ICacheService>(),
            NullLogger<ProductFeedService>.Instance,
            socialProductFeedGenerator: generator);

        var preview = await feedService.PreviewAsync(feed.Id);
        preview.ShouldNotBeNull();
        preview!.SampleProducts.Count.ShouldBe(2);
        preview.SampleProducts.ShouldContain(p => p.Sku == "VINYL-PRE" && !string.IsNullOrWhiteSpace(p.Name));
        preview.SampleProductIds.Count.ShouldBe(2);
    }

    #endregion

    #region 6. ConfigSync, Account Activation, DataSync & LineItem Extensions

    [Fact]
    public async Task ConfigSync_RoundTripsExpandedSettings_RejectsUnsafeUrls_AndDryRunUsesReadOnlyScope()
    {
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        await multiStore.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStore.GetDefaultStoreAsync())!;

        var configSync = new StoreConfigSyncService(scopeProvider, cacheService: _fixture.GetService<ICacheService>());

        var exported = await configSync.ExportAsync();
        exported.StoreSettings.ShouldNotBeNull();
        exported.StoreSettings!.Checkout.ShouldNotBeNull();
        exported.StoreSettings.Policies.ShouldNotBeNull();
        exported.StoreSettings.AbandonedCheckout.ShouldNotBeNull();
        exported.StoreSettings.InvoiceReminders.ShouldNotBeNull();
        exported.StoreSettings.PriceFreezeDurationMinutes.ShouldBe(1440);
        exported.StoreSettings.StoreMode.ShouldBe(StoreMode.Simple.ToString());

        // Dry-run diff against unchanged store reports Unchanged without persisting
        var unchangedDiff = await configSync.PreviewDiffAsync(new ConfigSyncImportRequestDto
        {
            DryRun = true,
            IncludeStoreSettings = true,
            Snapshot = exported
        });
        unchangedDiff.DryRun.ShouldBeTrue();
        unchangedDiff.UpdateCount.ShouldBe(0);

        // Mutate expanded settings and import
        exported.StoreSettings.PriceFreezeDurationMinutes = 720;
        exported.StoreSettings.EnableCrossBorderDynamicVat = true;
        exported.StoreSettings.HomeTaxCountryCode = "GB";
        exported.StoreSettings.StoreMode = StoreMode.Advanced.ToString();
        exported.StoreSettings.Checkout!.ShowOrderNotes = true;
        exported.StoreSettings.Checkout.CustomScriptUrl = "/scripts/checkout-enhancer.js";
        exported.StoreSettings.Policies!.TaxRegistrationNumber = "GB123456789";
        exported.StoreSettings.AbandonedCheckout!.MaxRecoveryEmails = 2;
        exported.StoreSettings.InvoiceReminders!.MaxOverdueReminders = 5;

        var importRes = await configSync.ImportAsync(new ConfigSyncImportRequestDto
        {
            DryRun = false,
            IncludeStoreSettings = true,
            Snapshot = exported
        });
        importRes.Success.ShouldBeTrue();

        await using (var db = _fixture.CreateDbContext())
        {
            var reloaded = await db.MerchelloStores.AsNoTracking().SingleAsync(s => s.Id == defaultStore.Id);
            reloaded.PriceFreezeDurationMinutes.ShouldBe(720);
            reloaded.EnableCrossBorderDynamicVat.ShouldBeTrue();
            reloaded.HomeTaxCountryCode.ShouldBe("GB");
            reloaded.StoreMode.ShouldBe(StoreMode.Advanced);
            reloaded.Checkout.ShowOrderNotes.ShouldBeTrue();
            reloaded.Checkout.CustomScriptUrl.ShouldBe("/scripts/checkout-enhancer.js");
            reloaded.Policies.TaxRegistrationNumber.ShouldBe("GB123456789");
            reloaded.AbandonedCheckout.MaxRecoveryEmails.ShouldBe(2);
            reloaded.InvoiceReminders.MaxOverdueReminders.ShouldBe(5);
        }

        // Unsafe javascript: CustomScriptUrl & invalid HomeTaxCountryCode are rejected
        exported.StoreSettings.Checkout.CustomScriptUrl = "javascript:alert(1)";
        exported.StoreSettings.HomeTaxCountryCode = "INVALID";
        var invalidRes = await configSync.ImportAsync(new ConfigSyncImportRequestDto
        {
            DryRun = false,
            IncludeStoreSettings = true,
            Snapshot = exported
        });
        invalidRes.Success.ShouldBeFalse();

        // S14-10: External third-party HTTPS CustomScriptUrl is rejected (matches SettingsApiController PCI script policy)
        exported.StoreSettings.HomeTaxCountryCode = "GB";
        exported.StoreSettings.Checkout.CustomScriptUrl = "https://evil.example/skimmer.js";
        var externalScriptRes = await configSync.ImportAsync(new ConfigSyncImportRequestDto
        {
            DryRun = false,
            IncludeStoreSettings = true,
            Snapshot = exported
        });
        externalScriptRes.Success.ShouldBeFalse();

        // S14-10 / S14-06: ConfigSyncApiController.ImportConfig fails closed with 403 Forbid when
        // permissionEvaluator is null or caller is a non-Administrator modifying CustomScriptUrl.
        exported.StoreSettings.Checkout.CustomScriptUrl = "/scripts/new-checkout-script.js";
        var nullEvalController = new Merchello.Controllers.ConfigSyncApiController(configSync);
        var nullEvalResult = await nullEvalController.ImportConfig(new ConfigSyncImportRequestDto
        {
            DryRun = false,
            IncludeStoreSettings = true,
            Snapshot = exported
        });
        nullEvalResult.ShouldBeOfType<Microsoft.AspNetCore.Mvc.ForbidResult>();
    }

    [Fact]
    public async Task CustomerAccountActivation_CrossStoreTokenMismatch_ReturnsInvalidOnValidateAndComplete()
    {
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        await multiStore.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStore.GetDefaultStoreAsync())!;
        var storeB = (await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Secondary Store",
            StoreKey = "secondary",
            StoreCurrencyCode = "EUR",
            DefaultShippingCountry = "FR"
        })).ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("crossstore@example.com", "Clara", "West");
        var defaultStoreInvoice = builder.CreateInvoice(customer.Email, 25m, customer);
        defaultStoreInvoice.StoreId = defaultStore.Id;
        await builder.SaveChangesAsync();

        var publishedTokens = new List<string>();
        var createdMembers = new List<MemberIdentityUser>();
        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(m => m.FindByEmailAsync(It.IsAny<string>())).ReturnsAsync((MemberIdentityUser?)null);
        memberManagerMock.Setup(m => m.ValidatePasswordAsync(It.IsAny<string>())).ReturnsAsync(IdentityResult.Success);
        memberManagerMock
            .Setup(m => m.CreateAsync(It.IsAny<MemberIdentityUser>(), It.IsAny<string>()))
            .ReturnsAsync((MemberIdentityUser u, string _) =>
            {
                createdMembers.Add(u);
                return IdentityResult.Success;
            });

        var notifMock = new Mock<IMerchelloNotificationPublisher>();
        notifMock
            .Setup(p => p.PublishAsync(It.IsAny<CustomerAccountActivationRequestedNotification>(), It.IsAny<CancellationToken>()))
            .Callback((CustomerAccountActivationRequestedNotification n, CancellationToken _) => publishedTokens.Add(n.ActivationToken))
            .Returns(Task.CompletedTask);

        var emailConfigMock = new Mock<IEmailConfigurationService>();
        emailConfigMock
            .Setup(e => e.GetEnabledByTopicAsync(Constants.EmailTopics.CustomerAccountActivation, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new EmailConfiguration { Id = Guid.NewGuid(), Topic = Constants.EmailTopics.CustomerAccountActivation, Enabled = true }]);

        var activationService = new CustomerAccountActivationService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            memberManagerMock.Object,
            Mock.Of<IMemberSignInManager>(),
            Mock.Of<IMemberGroupService>(),
            _fixture.GetService<ICustomerSegmentService>(),
            notifMock.Object,
            new EphemeralDataProtectionProvider(),
            _fixture.GetService<AuditTrailEntryFactory>(),
            Options.Create(new MerchelloSettings
            {
                DefaultMemberTypeAlias = "Member",
                DefaultMemberGroup = "MerchelloCustomers",
                Store = new StoreSettings { Name = "Store", WebsiteUrl = "https://shop.example.com" }
            }),
            NullLogger<CustomerAccountActivationService>.Instance,
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            emailConfigurationService: emailConfigMock.Object,
            storeContext: storeContext,
            multiStoreService: multiStore);

        // Issue token in Default Store scope
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            var sendRes = await activationService.SendInvitesAsync(new SendAccountActivationInvitesParameters
            {
                CustomerIds = [customer.Id]
            });
            sendRes.Success.ShouldBeTrue();
            publishedTokens.Count.ShouldBe(1);
        }

        // Attempt to validate & redeem in Store B scope -> MUST return Invalid without creating any member
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            var validateRes = await activationService.ValidateTokenAsync(publishedTokens[0]);
            validateRes.IsValid.ShouldBeFalse();
            validateRes.Status.ShouldBe(CustomerAccountActivationStatus.Invalid);

            var completeRes = await activationService.CompleteActivationAsync(new CompleteAccountActivationParameters
            {
                Token = publishedTokens[0],
                NewPassword = "Strong!Password2026"
            });
            completeRes.Success.ShouldBeFalse();
            completeRes.Status.ShouldBe(CustomerAccountActivationStatus.Invalid);
            createdMembers.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task DataSync_OrderTwoPassFulfillment_SingleFulfillmentDelivery_ProductCurrencyPreCheck_ReorderPreserved_AndOverviewActivationCount()
    {
        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var marketService = _fixture.GetService<IMarketService>();

        // Seed warehouse + market + customers for overview count
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "US");
        var linkedCustomer = builder.CreateCustomer("linked@example.com");
        linkedCustomer.MemberKey = Guid.NewGuid();
        var synthesized = builder.CreateCustomer("phone-only@imported.local");
        synthesized.ExtendedData["DataSync:SynthesizedEmail"] = true;
        var anonymized = builder.CreateCustomer("anon@deleted.invalid");
        anonymized.IsAnonymized = true;
        builder.CreateCustomer("eligible1@example.com");
        builder.CreateCustomer("eligible2@example.com");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. Overview PendingActivationCustomerCount counts ONLY real unlinked non-anonymized customers (2)
        var overview = await dataSyncService.GetOverviewAsync();
        overview.PendingActivationCustomerCount.ShouldBe(2);

        // 2. ProductDataSync: mismatched market currency column skips BEFORE creating orphan PriceList, AND preserves ReorderPoint/ReorderQuantity
        var euMarketRes = await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "EU Market",
            Alias = "eu-market",
            CurrencyCode = "EUR",
            CountryCodes = ["DE", "FR"]
        });
        euMarketRes.Success.ShouldBeTrue();

        var productCsv =
            "Handle,Title,Body (HTML),Vendor,Product Category,Type,Tags,Published,Option1 Name,Option1 Value,Variant SKU,Variant Inventory Tracker,Variant Inventory Qty,Variant Price,Price / EU Market (USD)\n" +
            "sync-mug,Sync Mug,<p>Mug</p>,Acme,,Drinkware,mug,true,Title,Default Title,SYNC-MUG-1,shopify,15,20.00,25.00\n";

        var prodRun1 = await ImportCsvAsync(dataSyncService, DataSyncEntityType.Products, "products-1.csv", productCsv);
        prodRun1.Status.ShouldBe(DataSyncRunStatus.CompletedWithErrors);
        prodRun1.ErrorCount.ShouldBe(0);
        prodRun1.WarningCount.ShouldBeGreaterThan(0);
        prodRun1.ItemsCreated.ShouldBe(1);

        // No orphan PriceList created for EU Market because USD != EUR
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.PriceLists.AsNoTracking().CountAsync()).ShouldBe(0);

            // Set ReorderPoint & ReorderQuantity on imported variant warehouse row
            var pw = await db.ProductWarehouses
                .SingleAsync(x => x.WarehouseId == warehouse.Id && x.Product!.Sku == "SYNC-MUG-1");
            pw.ReorderPoint = 8;
            pw.ReorderQuantity = 24;
            await db.SaveChangesAsync();
        }

        // Re-import updated stock quantity -> ReorderPoint & ReorderQuantity MUST be preserved
        var productCsv2 =
            "Handle,Title,Body (HTML),Vendor,Product Category,Type,Tags,Published,Option1 Name,Option1 Value,Variant SKU,Variant Inventory Tracker,Variant Inventory Qty,Variant Price\n" +
            "sync-mug,Sync Mug,<p>Mug</p>,Acme,,Drinkware,mug,true,Title,Default Title,SYNC-MUG-1,shopify,30,20.00\n";

        var prodRun2 = await ImportCsvAsync(
            dataSyncService,
            DataSyncEntityType.Products,
            "products-2.csv",
            productCsv2,
            opts => opts.UpdateMode = DataSyncUpdateMode.CreateAndUpdate);
        prodRun2.Status.ShouldBe(DataSyncRunStatus.Completed);

        await using (var db = _fixture.CreateDbContext())
        {
            var pw = await db.ProductWarehouses.AsNoTracking()
                .SingleAsync(x => x.WarehouseId == warehouse.Id && x.Product!.Sku == "SYNC-MUG-1");
            pw.Stock.ShouldBe(30);
            pw.ReorderPoint.ShouldBe(8);
            pw.ReorderQuantity.ShouldBe(24);
        }

        // 3. OrderDataSync: single-fulfillment FulfillmentsJson stamps ExternalId & DeliveredAtUtc, and 2-pass multi-fulfillment protects untracked F-1
        var singleOrderCsv1 = OrdersHeader +
            "ORD-SYNC-1,buyer@example.com,2026-01-10T10:00:00Z,paid,2026-01-10T10:00:05Z,partial,2026-01-11T10:00:00Z,,USD,50.00,10.00,0.00,60.00,,0.00,0.00,0.00,Shopify Payments,Standard,,,,1,Sync Mug,50.00,SYNC-MUG-1,true,Alex Buyer,10 High St,London,GB,SW1A 1AA\n";
        var ordRun1 = await ImportCsvAsync(dataSyncService, DataSyncEntityType.Orders, "ord-1.csv", singleOrderCsv1);
        ordRun1.ItemsCreated.ShouldBe(1);

        var deliveredAt = new DateTime(2026, 1, 14, 12, 0, 0, DateTimeKind.Utc);
        var singleFulfillJson = JsonSerializer.Serialize(new List<DataSyncFulfillmentEntry>
        {
            new()
            {
                ExternalId = "F-SINGLE-1",
                Status = "DELIVERED",
                DeliveredAtUtc = deliveredAt,
                TrackingNumber = "TRK-SINGLE-1",
                TrackingCompany = "DHL"
            }
        }, CamelCaseJson).Replace("\"", "\"\"");

        var singleOrderCsv2 = OrdersHeader.TrimEnd('\n') + ",Merchello:FulfillmentsJson\n" +
            $"ORD-SYNC-1,buyer@example.com,2026-01-10T10:00:00Z,paid,2026-01-10T10:00:05Z,partial,2026-01-11T10:00:00Z,,USD,50.00,10.00,0.00,60.00,,0.00,0.00,0.00,Shopify Payments,Standard,,,,1,Sync Mug,50.00,SYNC-MUG-1,true,Alex Buyer,10 High St,London,GB,SW1A 1AA,\"{singleFulfillJson}\"\n";

        var ordRun2 = await ImportCsvAsync(
            dataSyncService,
            DataSyncEntityType.Orders,
            "ord-2.csv",
            singleOrderCsv2,
            opts => opts.UpdateMode = DataSyncUpdateMode.CreateAndUpdate);
        ordRun2.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await db.Invoices
                .AsNoTracking()
                .Include(i => i.Orders!).ThenInclude(o => o.Shipments)
                .SingleAsync(i => i.InvoiceNumber == "ORD-SYNC-1");
            var ship = inv.Orders!.Single().Shipments!.Single();
            ship.Status.ShouldBe(ShipmentStatus.Delivered);
            ship.TrackingNumber.ShouldBe("TRK-SINGLE-1");
            ship.ActualDeliveryDate.ShouldBe(deliveredAt);
            ship.ExtendedData["DataSync:ExternalFulfillmentId"].UnwrapJsonElement().ShouldNotBeNull().ToString().ShouldBe("F-SINGLE-1");
        }

        // 3b. Two-pass multi-fulfillment matching: untracked existing shipment F-1 must NOT be hijacked by incoming F-2 listed first
        var multiInitJson = JsonSerializer.Serialize(new List<DataSyncFulfillmentEntry>
        {
            new() { ExternalId = "F-1", Status = "IN_TRANSIT" }
        }, CamelCaseJson).Replace("\"", "\"\"");

        var multiOrderCsv1 = OrdersHeader.TrimEnd('\n') + ",Merchello:FulfillmentsJson\n" +
            $"ORD-SYNC-2,buyer@example.com,2026-01-10T10:00:00Z,paid,2026-01-10T10:00:05Z,partial,2026-01-11T10:00:00Z,,USD,100.00,10.00,0.00,110.00,,0.00,0.00,0.00,Shopify Payments,Standard,,,,2,Sync Mug,50.00,SYNC-MUG-1,true,Alex Buyer,10 High St,London,GB,SW1A 1AA,\"{multiInitJson}\"\n";
        var multiRun1 = await ImportCsvAsync(dataSyncService, DataSyncEntityType.Orders, "ord-multi-1.csv", multiOrderCsv1);
        multiRun1.ItemsCreated.ShouldBe(1);

        var multiResyncJson = JsonSerializer.Serialize(new List<DataSyncFulfillmentEntry>
        {
            new() { ExternalId = "F-2", TrackingNumber = "TRK-2", TrackingCompany = "UPS", Status = "IN_TRANSIT" },
            new() { ExternalId = "F-1", Status = "DELIVERED", DeliveredAtUtc = deliveredAt }
        }, CamelCaseJson).Replace("\"", "\"\"");

        var multiOrderCsv2 = OrdersHeader.TrimEnd('\n') + ",Merchello:FulfillmentsJson\n" +
            $"ORD-SYNC-2,buyer@example.com,2026-01-10T10:00:00Z,paid,2026-01-10T10:00:05Z,fulfilled,2026-01-12T10:00:00Z,,USD,100.00,10.00,0.00,110.00,,0.00,0.00,0.00,Shopify Payments,Standard,,,,2,Sync Mug,50.00,SYNC-MUG-1,true,Alex Buyer,10 High St,London,GB,SW1A 1AA,\"{multiResyncJson}\"\n";
        var multiRun2 = await ImportCsvAsync(
            dataSyncService,
            DataSyncEntityType.Orders,
            "ord-multi-2.csv",
            multiOrderCsv2,
            opts => opts.UpdateMode = DataSyncUpdateMode.CreateAndUpdate);
        multiRun2.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await db.Invoices
                .AsNoTracking()
                .Include(i => i.Orders!).ThenInclude(o => o.Shipments)
                .SingleAsync(i => i.InvoiceNumber == "ORD-SYNC-2");
            var shipments = inv.Orders!.Single().Shipments!.ToList();
            shipments.Count.ShouldBe(2);

            var f1Ship = shipments.Single(s =>
                s.ExtendedData.TryGetValue("DataSync:ExternalFulfillmentId", out var v) &&
                string.Equals(v.UnwrapJsonElement()?.ToString(), "F-1", StringComparison.OrdinalIgnoreCase));
            var f2Ship = shipments.Single(s =>
                s.ExtendedData.TryGetValue("DataSync:ExternalFulfillmentId", out var v) &&
                string.Equals(v.UnwrapJsonElement()?.ToString(), "F-2", StringComparison.OrdinalIgnoreCase));

            f1Ship.TrackingNumber.ShouldBeNull();
            f1Ship.Status.ShouldBe(ShipmentStatus.Delivered);
            f2Ship.TrackingNumber.ShouldBe("TRK-2");
        }

        // 4. LineItemDisplayExtensions.GetProductRootName unwraps JsonElement cleanly
        var jsonElement = JsonDocument.Parse("\"Merino Wool Coat\"").RootElement.Clone();
        var lineItem = new LineItem
        {
            Name = "Fallback Variant Name",
            ExtendedData = new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.ProductRootName] = jsonElement
            }
        };
        lineItem.GetProductRootName().ShouldBe("Merino Wool Coat");
    }

    private static async Task<DataSyncRunDto> ImportCsvAsync(
        IDataSyncService dataSyncService,
        DataSyncEntityType expectedEntity,
        string fileName,
        string csv,
        Action<DataSyncImportOptionsDto>? configureOptions = null)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var sessionRes = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream,
            FileName = fileName
        });
        sessionRes.Success.ShouldBeTrue();
        var session = sessionRes.ResultObject!;
        session.EntityType.ShouldBe(expectedEntity);

        if (configureOptions != null)
        {
            configureOptions(session.Options);
            var updated = await dataSyncService.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto
            {
                Options = session.Options
            });
            updated.Success.ShouldBeTrue();
        }

        var commitRes = await dataSyncService.CommitSessionAsync(session.Id, null, "TestRunner");
        commitRes.Success.ShouldBeTrue();
        (await dataSyncService.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        return (await dataSyncService.GetRunAsync(commitRes.ResultObject!.Id))!;
    }

    #endregion
}
