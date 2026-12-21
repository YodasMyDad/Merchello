using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.BackInStock.Dtos;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.BackInStock.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Email.Models;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.BackInStock;

[Collection("Integration Tests")]
public class Phase19BackInStockWaitlistTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IBackInStockService _backInStockService;
    private readonly IProductService _productService;
    private readonly IProductBundleService _bundleService;
    private readonly ICustomerPrivacyService _privacyService;
    private readonly ICustomerMergeService _mergeService;
    private readonly IEFCoreScopeProvider<MerchelloDbContext> _scopeProvider;

    public Phase19BackInStockWaitlistTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _backInStockService = fixture.GetService<IBackInStockService>();
        _productService = fixture.GetService<IProductService>();
        _bundleService = fixture.GetService<IProductBundleService>();
        _privacyService = fixture.GetService<ICustomerPrivacyService>();
        _mergeService = fixture.GetService<ICustomerMergeService>();
        _scopeProvider = fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
    }

    private async Task<(ProductRoot Root, Product Variant, Core.Warehouses.Models.Warehouse Warehouse)> SeedOutOfStockProductAsync(
        string sku = "OOS-SKU-1",
        int stock = 0)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Primary Warehouse", "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 10m);
        var productType = builder.CreateProductType("General", "general");
        var root = builder.CreateProductRoot("Limited Edition Mug", taxGroup, productType);
        var variant = builder.CreateProduct("Limited Edition Mug - Black", root, price: 25m);
        variant.Sku = sku;
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(variant, warehouse, stock: stock, trackStock: true);
        await builder.SaveChangesAsync();
        return (root, variant, warehouse);
    }

    private async Task SeedEnabledBackInStockEmailTemplateAsync()
    {
        using var scope = _scopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync(async db =>
        {
            db.EmailConfigurations.Add(new EmailConfiguration
            {
                Id = Guid.NewGuid(),
                Name = "Back In Stock Alert",
                Topic = Constants.EmailTopics.InventoryBackInStock,
                Enabled = true,
                TemplatePath = "BackInStockNotification.cshtml",
                ToExpression = "{{customer.email}}",
                SubjectExpression = "{{product.name}} is back in stock!",
                DateCreated = DateTime.UtcNow,
                DateModified = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
            return true;
        });
        scope.Complete();
    }

    [Fact]
    public async Task Subscribe_DeduplicatesRejectsInStockAndHoneypotSilentlySucceeds()
    {
        var (_, oosVariant, _) = await SeedOutOfStockProductAsync("OOS-01", stock: 0);
        var (_, inStockVariant, _) = await SeedOutOfStockProductAsync("INSTOCK-01", stock: 5);

        // Product status shows CanSubscribe = true for out-of-stock, false for in-stock
        var oosStatus = await _backInStockService.GetProductStatusAsync(oosVariant.Id);
        oosStatus.IsWaitlistEnabled.ShouldBeTrue();
        oosStatus.IsInStock.ShouldBeFalse();
        oosStatus.CanSubscribe.ShouldBeTrue();

        var inStockStatus = await _backInStockService.GetProductStatusAsync(inStockVariant.Id);
        inStockStatus.IsInStock.ShouldBeTrue();
        inStockStatus.CanSubscribe.ShouldBeFalse();

        // Rejects subscribing to in-stock product
        var inStockSub = await _backInStockService.SubscribeAsync(new SubscribeBackInStockParameters
        {
            ProductId = inStockVariant.Id,
            Email = "buyer@example.com"
        });
        inStockSub.Success.ShouldBeFalse();

        // First subscribe succeeds
        var first = await _backInStockService.SubscribeAsync(new SubscribeBackInStockParameters
        {
            ProductId = oosVariant.Id,
            Email = "Shopper@Example.com",
            Culture = "en-GB"
        });
        first.Success.ShouldBeTrue();
        first.ResultObject!.Success.ShouldBeTrue();
        first.ResultObject.AlreadySubscribed.ShouldBeFalse();

        // Duplicate subscribe (different casing/whitespace) is idempotent
        var duplicate = await _backInStockService.SubscribeAsync(new SubscribeBackInStockParameters
        {
            ProductId = oosVariant.Id,
            Email = "  shopper@example.com "
        });
        duplicate.Success.ShouldBeTrue();
        duplicate.ResultObject!.AlreadySubscribed.ShouldBeTrue();

        // Controller honeypot silently returns 200 without creating a DB row
        var rateLimiterMock = new Mock<IRateLimiter>();
        rateLimiterMock.Setup(r => r.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.Allowed(1, 10));
        var controller = new StorefrontBackInStockApiController(_backInStockService, rateLimiterMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var hpResponse = await controller.Subscribe(new SubscribeBackInStockDto
        {
            ProductId = oosVariant.Id,
            Email = "bot@spam.example",
            Website = "https://spam.example"
        });
        var hpOk = hpResponse.ShouldBeOfType<OkObjectResult>();
        var hpBody = hpOk.Value.ShouldBeOfType<BackInStockSubscribeResultDto>();
        hpBody.Success.ShouldBeTrue();

        var page = await _backInStockService.QuerySubscriptionsAsync(new BackInStockQueryParameters
        {
            ProductId = oosVariant.Id
        });
        page.TotalItems.ShouldBe(1);
    }

    [Fact]
    public async Task MultiStoreIsolation_AllowsIndependentSubscriptionsPerStore_ViaPairedUniqueIndexes()
    {
        var (_, oosVariant, _) = await SeedOutOfStockProductAsync("MULTI-OOS", stock: 0);
        var storeA = Guid.NewGuid();
        var storeB = Guid.NewGuid();
        var storeContext = (StoreContext)_fixture.GetService<IStoreContext>();

        // Subscribe on Store A
        using (storeContext.BeginScope(storeA, "store-a", isDefaultStore: false, isMultiStoreActive: true))
        {
            var resA = await _backInStockService.SubscribeAsync(new SubscribeBackInStockParameters
            {
                ProductId = oosVariant.Id,
                Email = "global@example.com"
            });
            resA.Success.ShouldBeTrue();
            resA.ResultObject!.AlreadySubscribed.ShouldBeFalse();
        }

        // Same email + product on Store B succeeds independently
        using (storeContext.BeginScope(storeB, "store-b", isDefaultStore: false, isMultiStoreActive: true))
        {
            var resB = await _backInStockService.SubscribeAsync(new SubscribeBackInStockParameters
            {
                ProductId = oosVariant.Id,
                Email = "global@example.com"
            });
            resB.Success.ShouldBeTrue();
            resB.ResultObject!.AlreadySubscribed.ShouldBeFalse();

            var summaryB = await _backInStockService.GetSummaryAsync();
            summaryB.ActiveCount.ShouldBe(1);
        }

        // Store A sees only its 1 subscription
        using (storeContext.BeginScope(storeA, "store-a", isDefaultStore: false, isMultiStoreActive: true))
        {
            var summaryA = await _backInStockService.GetSummaryAsync();
            summaryA.ActiveCount.ShouldBe(1);
        }
    }

    [Fact]
    public async Task Restock_TriggersAndDispatchesFifoNotifications_AndRfc8058UnsubscribeDoesNotMutateOnGet()
    {
        var (_, oosVariant, warehouse) = await SeedOutOfStockProductAsync("RESTOCK-01", stock: 0);

        await _backInStockService.SubscribeAsync(new SubscribeBackInStockParameters
        {
            ProductId = oosVariant.Id,
            Email = "first@example.com"
        });
        await _backInStockService.SubscribeAsync(new SubscribeBackInStockParameters
        {
            ProductId = oosVariant.Id,
            Email = "second@example.com"
        });

        // Before restock: 0 notifications sent
        var beforeCount = await _backInStockService.ProcessRestockNotificationsAsync();
        beforeCount.ShouldBe(0);

        // Verify RFC 8058 unsubscribe flow on second subscriber before restock
        BackInStockSubscription secondEntity;
        using (var scope = _scopeProvider.CreateScope())
        {
            secondEntity = await scope.ExecuteWithContextAsync(async db =>
                await db.BackInStockSubscriptions.AsNoTracking()
                    .FirstAsync(s => s.NormalizedEmail == "second@example.com"));
            scope.Complete();
        }
        var token = _backInStockService.GenerateUnsubscribeToken(secondEntity);

        var rateLimiterMock = new Mock<IRateLimiter>();
        rateLimiterMock.Setup(r => r.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.Allowed(1, 20));
        var unsubController = new BackInStockUnsubscribeController(_backInStockService, rateLimiterMock.Object);
        var getHttp = new DefaultHttpContext();
        unsubController.ControllerContext = new ControllerContext { HttpContext = getHttp };

        // GET renders confirmation view and MUST NOT mutate subscription status
        var getResult = await unsubController.Index(token, CancellationToken.None);
        var getView = getResult.ShouldBeOfType<ViewResult>();
        getView.ViewName.ShouldBe(BackInStockUnsubscribeController.ViewName);
        var getVm = getView.Model.ShouldBeOfType<BackInStockUnsubscribeController.WaitlistUnsubscribeViewModel>();
        getVm.Token.ShouldBe(token);
        getVm.IsProcessed.ShouldBeFalse();
        getVm.HeadingKey.ShouldBe("waitlist.unsubscribeHeading");
        getVm.MessageKey.ShouldBe("waitlist.unsubscribeConfirmMessage");
        var validatedStillActive = await _backInStockService.ValidateUnsubscribeTokenAsync(token);
        validatedStillActive.ShouldNotBeNull();
        validatedStillActive!.Status.ShouldBe(BackInStockSubscriptionStatus.Active);

        // POST with RFC 8058 List-Unsubscribe=One-Click unsubscribes immediately
        var postHttp = new DefaultHttpContext();
        postHttp.Request.ContentType = "application/x-www-form-urlencoded";
        postHttp.Request.Form = new FormCollection(new Dictionary<string, StringValues>
        {
            ["List-Unsubscribe"] = "One-Click"
        });
        unsubController.ControllerContext = new ControllerContext { HttpContext = postHttp };
        var postResult = await unsubController.Confirm(token, formToken: null, CancellationToken.None);
        postResult.ShouldBeOfType<OkObjectResult>();

        // Now restock variant via IProductService.UpdateVariantStock (0 -> 10)
        var restocked = await _productService.UpdateVariantStock(new UpdateVariantStockParameters
        {
            VariantId = oosVariant.Id,
            WarehouseId = warehouse.Id,
            Stock = 10,
            TrackStock = true
        });
        restocked.Success.ShouldBeTrue();

        // Process restock notifications without an enabled email template -> returns 0 and preserves Active status
        var notifiedWithoutTemplate = await _backInStockService.ProcessRestockNotificationsAsync();
        notifiedWithoutTemplate.ShouldBe(0);

        // Enable the back-in-stock email template -> only "first@example.com" (Active) gets notified
        await SeedEnabledBackInStockEmailTemplateAsync();
        var notifiedCount = await _backInStockService.ProcessRestockNotificationsAsync();
        notifiedCount.ShouldBe(1);

        var page = await _backInStockService.QuerySubscriptionsAsync(new BackInStockQueryParameters
        {
            ProductId = oosVariant.Id
        });
        page.Items.First(i => i.Email == "first@example.com").Status.ShouldBe(BackInStockSubscriptionStatus.Notified);
        page.Items.First(i => i.Email == "second@example.com").Status.ShouldBe(BackInStockSubscriptionStatus.Unsubscribed);
    }

    [Fact]
    public async Task ExplodedBundle_RestockingComponentsNotifiesBundleSubscribers()
    {
        var (_, compVariant, warehouse) = await SeedOutOfStockProductAsync("COMP-SKU-1", stock: 0);

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 10m);
        var productType = builder.CreateProductType("Bundles", "bundles");
        var bundleRoot = builder.CreateProductRoot("Coffee Gift Bundle", taxGroup, productType);
        var bundleVariant = builder.CreateProduct("Coffee Gift Bundle - Default", bundleRoot, price: 60m);
        bundleVariant.Sku = "BUNDLE-1";
        bundleVariant.IsBundle = true;
        builder.AddWarehouseToProductRoot(bundleRoot, warehouse);
        builder.CreateProductWarehouse(bundleVariant, warehouse, stock: 0, trackStock: false);
        await builder.SaveChangesAsync();

        var saveBundle = await _bundleService.SaveBundleConfigAsync(bundleVariant.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components =
            [
                new ProductBundleComponentInputDto
                {
                    ComponentProductId = compVariant.Id,
                    Quantity = 2,
                    IsOptional = false
                }
            ]
        });
        saveBundle.Success.ShouldBeTrue();

        // Subscribe to bundle while component has 0 stock
        var sub = await _backInStockService.SubscribeAsync(new SubscribeBackInStockParameters
        {
            ProductId = bundleVariant.Id,
            Email = "bundle.fan@example.com"
        });
        sub.Success.ShouldBeTrue();

        // Restock only 1 unit (bundle requires 2) -> still not enough
        await _productService.UpdateVariantStock(new UpdateVariantStockParameters
        {
            VariantId = compVariant.Id,
            WarehouseId = warehouse.Id,
            Stock = 1,
            TrackStock = true
        });
        (await _backInStockService.ProcessRestockNotificationsAsync()).ShouldBe(0);

        // Restock to 2 units -> bundle now has 1 available kit -> subscriber notified once email template is enabled!
        await SeedEnabledBackInStockEmailTemplateAsync();
        await _productService.UpdateVariantStock(new UpdateVariantStockParameters
        {
            VariantId = compVariant.Id,
            WarehouseId = warehouse.Id,
            Stock = 2,
            TrackStock = true
        });
        (await _backInStockService.ProcessRestockNotificationsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task GdprDsarExport_Erasure_AndCustomerMerge_HandleBackInStockSubscriptionsCompletely()
    {
        var (_, oosVariant, _) = await SeedOutOfStockProductAsync("GDPR-OOS-1", stock: 0);
        var builder = _fixture.CreateDataBuilder();
        var customerA = builder.CreateCustomer(email: "alice.waitlist@example.com", firstName: "Alice", lastName: "Smith");
        var customerB = builder.CreateCustomer(email: "alice.dup@example.com", firstName: "Alice", lastName: "S");
        await builder.SaveChangesAsync();

        var subB = await _backInStockService.SubscribeAsync(new SubscribeBackInStockParameters
        {
            ProductId = oosVariant.Id,
            Email = customerB.Email,
            CustomerId = customerB.Id
        });
        subB.Success.ShouldBeTrue();

        // 1. Merge customerB into customerA -> subscription CustomerId reassigned to customerA
        var mergeResult = await _mergeService.MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = customerB.Id,
            TargetCustomerId = customerA.Id
        });
        mergeResult.Success.ShouldBeTrue();

        BackInStockSubscription mergedSub;
        using (var scope = _scopeProvider.CreateScope())
        {
            mergedSub = await scope.ExecuteWithContextAsync(async db =>
                await db.BackInStockSubscriptions.AsNoTracking().FirstAsync());
            scope.Complete();
        }
        mergedSub.CustomerId.ShouldBe(customerA.Id);

        // Seed an OutboundDelivery for that BackInStockSubscription to verify GDPR scrubbing
        var deliveryId = Guid.NewGuid();
        using (var scope = _scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.OutboundDeliveries.Add(new OutboundDelivery
                {
                    Id = deliveryId,
                    DeliveryType = OutboundDeliveryType.Email,
                    Topic = Constants.EmailTopics.InventoryBackInStock,
                    EntityType = "BackInStockSubscription",
                    EntityId = mergedSub.Id,
                    EmailRecipients = customerB.Email,
                    EmailSubject = "Limited Edition Mug is back in stock!",
                    EmailBody = "<p>Hi alice.dup@example.com</p>",
                    Status = OutboundDeliveryStatus.Succeeded
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        // 2. DSAR Export includes BackInStockSubscriptions (merged onto target customer's email)
        var dsar = await _privacyService.ExportCustomerDataAsync(new ExportCustomerDataParameters
        {
            CustomerId = customerA.Id,
            IncludeOperationalLogs = true
        });
        dsar.Success.ShouldBeTrue();
        dsar.ResultObject!.BackInStockSubscriptions.Count.ShouldBe(1);
        dsar.ResultObject.BackInStockSubscriptions[0].Email.ShouldBe(customerA.Email);

        // 3. GDPR Erasure deletes BackInStockSubscriptions and scrubs OutboundDelivery PII
        var erase = await _privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customerA.Id,
            Reason = "GDPR erasure integration test",
            ActorUserName = "gdpr-test"
        });
        erase.Success.ShouldBeTrue();

        using (var scope = _scopeProvider.CreateScope())
        {
            var remainingSubs = await scope.ExecuteWithContextAsync(async db =>
                await db.BackInStockSubscriptions.AsNoTracking().CountAsync());
            var scrubbedDelivery = await scope.ExecuteWithContextAsync(async db =>
                await db.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == deliveryId));
            scope.Complete();

            remainingSubs.ShouldBe(0);
            (scrubbedDelivery.EmailRecipients ?? string.Empty).ShouldNotContain("alice.dup@example.com");
            (scrubbedDelivery.EmailBody ?? string.Empty).ShouldNotContain("alice.dup@example.com");
        }
    }
}
