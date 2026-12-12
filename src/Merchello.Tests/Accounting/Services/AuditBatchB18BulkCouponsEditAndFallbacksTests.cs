using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Testing.Host;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

[Collection("Integration Tests")]
public class AuditBatchB18BulkCouponsEditAndFallbacksTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB18BulkCouponsEditAndFallbacksTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S07_05_EditInvoiceAsync_BulkCouponAddStampsCouponCodeId_AndRemoveDecrementsRedemptionCount()
    {
        _fixture.ResetDatabase();

        var discountService = _fixture.GetService<IDiscountService>();
        var invoiceEditService = _fixture.GetService<IInvoiceEditService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var root = builder.CreateProductRoot("Boots", taxGroup);
        var product = builder.CreateProduct("Boots 10", root, price: 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 20, trackStock: true);
        var invoice = builder.CreateInvoice(total: 100m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        builder.CreateLineItem(order, product, quantity: 1, amount: 100m);
        await builder.SaveChangesAsync();

        var discountRes = await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Single-Use Bulk Pool",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "BULKBASE",
            IsBulkCodePool = true,
            ValueType = DiscountValueType.FixedAmount,
            Value = 20m,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        discountRes.Success.ShouldBeTrue();
        var discount = discountRes.ResultObject!;
        await discountService.ActivateAsync(discount.Id);

        var coupon = new DiscountCouponCode
        {
            Id = Guid.NewGuid(),
            DiscountId = discount.Id,
            Code = "SINGLE-ONCE-01",
            BatchName = "Batch1",
            MaxRedemptions = 1,
            RedemptionCount = 0,
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.DiscountCouponCodes.Add(coupon);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act 1: Apply bulk coupon via EditInvoiceAsync
        var applyResult = await invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = new EditInvoiceDto
            {
                OrderDiscountCodes = ["SINGLE-ONCE-01"],
                EditReason = "Apply bulk coupon"
            }
        });
        applyResult.Success.ShouldBeTrue(applyResult.ErrorMessage);

        _fixture.DbContext.ChangeTracker.Clear();
        var usage = await _fixture.DbContext.DiscountUsages.AsNoTracking()
            .SingleAsync(u => u.DiscountId == discount.Id && u.InvoiceId == invoice.Id);
        usage.DiscountCouponCodeId.ShouldBe(coupon.Id);

        var redeemedCoupon = await _fixture.DbContext.DiscountCouponCodes.AsNoTracking()
            .SingleAsync(c => c.Id == coupon.Id);
        redeemedCoupon.RedemptionCount.ShouldBe(1);
        redeemedCoupon.RedeemedInvoiceId.ShouldBe(invoice.Id);

        var discountLineId = await _fixture.DbContext.LineItems.AsNoTracking()
            .Where(li => li.OrderId == order.Id && li.LineItemType == LineItemType.Discount)
            .Select(li => li.Id)
            .SingleAsync();

        // Act 2: Remove the bulk coupon via EditInvoiceAsync -> RedemptionCount must return to 0!
        var removeResult = await invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = new EditInvoiceDto
            {
                RemovedOrderDiscounts = [discountLineId],
                EditReason = "Remove bulk coupon"
            }
        });
        removeResult.Success.ShouldBeTrue(removeResult.ErrorMessage);

        _fixture.DbContext.ChangeTracker.Clear();
        var releasedCoupon = await _fixture.DbContext.DiscountCouponCodes.AsNoTracking()
            .SingleAsync(c => c.Id == coupon.Id);
        releasedCoupon.RedemptionCount.ShouldBe(0);
        releasedCoupon.RedeemedInvoiceId.ShouldBeNull();
        releasedCoupon.RedeemedByCustomerId.ShouldBeNull();
        releasedCoupon.RedeemedAtUtc.ShouldBeNull();

        var remainingUsages = await _fixture.DbContext.DiscountUsages.AsNoTracking()
            .Where(u => u.DiscountId == discount.Id && u.InvoiceId == invoice.Id)
            .ToListAsync();
        remainingUsages.ShouldBeEmpty();

        // Act 3: Code can be redeemed again after removal (and direct RemoveUsageAsync also decrements)
        var reApplyResult = await invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = new EditInvoiceDto
            {
                OrderDiscountCodes = ["SINGLE-ONCE-01"],
                EditReason = "Re-apply released coupon"
            }
        });
        reApplyResult.Success.ShouldBeTrue(reApplyResult.ErrorMessage);

        await discountService.RemoveUsageAsync(discount.Id, invoice.Id);

        _fixture.DbContext.ChangeTracker.Clear();
        var releasedByService = await _fixture.DbContext.DiscountCouponCodes.AsNoTracking()
            .SingleAsync(c => c.Id == coupon.Id);
        releasedByService.RedemptionCount.ShouldBe(0);
        releasedByService.RedeemedInvoiceId.ShouldBeNull();
    }

    [Fact]
    public async Task S07_05_EditInvoiceAsync_UsageLimitExhausted_FailsAndRollsBackDiscountLineItem()
    {
        _fixture.ResetDatabase();

        var discountService = _fixture.GetService<IDiscountService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var root = builder.CreateProductRoot("Bag", taxGroup);
        var product = builder.CreateProduct("Bag S", root, price: 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 20, trackStock: true);

        var otherInvoice = builder.CreateInvoice(total: 100m);
        var invoice = builder.CreateInvoice(total: 100m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        builder.CreateLineItem(order, product, quantity: 1, amount: 100m);
        await builder.SaveChangesAsync();

        var discountRes = await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Limited Once",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "ONCEONLY",
            ValueType = DiscountValueType.FixedAmount,
            Value = 15m,
            TotalUsageLimit = 1,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        discountRes.Success.ShouldBeTrue();
        var discount = discountRes.ResultObject!;
        await discountService.ActivateAsync(discount.Id);

        // Exhaust the TotalUsageLimit = 1 on otherInvoice
        var recorded = await discountService.TryRecordUsageAsync(discount.Id, otherInvoice.Id, otherInvoice.CustomerId, 15m, 1, null);
        recorded.ShouldBeTrue();

        // Simulate TOCTOU where ValidateCodeAsync passed just before the final usage committed
        var engineMock = new Mock<IDiscountEngine>();
        engineMock
            .Setup(e => e.ValidateCodeAsync("ONCEONLY", It.IsAny<DiscountContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DiscountValidationResult.Valid(discount));
        engineMock
            .Setup(e => e.CalculateAsync(discount, It.IsAny<DiscountContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DiscountCalculationResult { Success = true, TotalDiscountAmount = 15m });

        var editService = CreateInvoiceEditServiceWithOverrides(discountEngine: engineMock.Object);

        var editResult = await editService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = new EditInvoiceDto
            {
                OrderDiscountCodes = ["ONCEONLY"],
                EditReason = "Attempt to breach limit"
            }
        });

        editResult.Success.ShouldBeFalse();

        _fixture.DbContext.ChangeTracker.Clear();
        var persistedDiscounts = await _fixture.DbContext.LineItems.AsNoTracking()
            .Where(li => li.OrderId == order.Id && li.LineItemType == LineItemType.Discount)
            .ToListAsync();
        persistedDiscounts.ShouldBeEmpty();

        var usagesForInvoice = await _fixture.DbContext.DiscountUsages.AsNoTracking()
            .Where(u => u.InvoiceId == invoice.Id)
            .ToListAsync();
        usagesForInvoice.ShouldBeEmpty();
    }

    [Fact]
    public async Task S07_05_EditInvoiceAsync_ExternalTaxRunsOutsideWriteScope_AndEntersInvoiceStoreBScopeInAllStoresMode()
    {
        _fixture.ResetDatabase();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-edit",
            DisplayName = "Store B",
            StoreCurrencyCode = "GBP"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("UK WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("UK 20%", 20m);
        var root = builder.CreateProductRoot("Hat", taxGroup);
        var product = builder.CreateProduct("Hat M", root, price: 50m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 20, trackStock: true);
        var invoice = builder.CreateInvoice(total: 50m);
        invoice.StoreId = storeB.Id;
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        order.StoreId = storeB.Id;
        var lineItem = builder.CreateLineItem(order, product, quantity: 1, amount: 50m);
        await builder.SaveChangesAsync();

        Guid? observedStoreIdDuringTax = null;
        bool? scopeHeldDuringTax = null;

        var taxOrchestrationMock = new Mock<ITaxOrchestrationService>();
        taxOrchestrationMock
            .Setup(x => x.CalculateAsync(It.IsAny<TaxOrchestrationRequest>(), It.IsAny<CancellationToken>()))
            .Returns((TaxOrchestrationRequest _, CancellationToken _) =>
            {
                observedStoreIdDuringTax = storeContext.CurrentStoreId;

                // A scope opened here would NEST into any scope EditInvoiceAsync still held (same DbContext and
                // transaction) and succeed either way, so probe the ambient scope of the calling flow instead.
                scopeHeldDuringTax = TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider);
                return Task.FromResult(TaxOrchestrationResult.Centralized());
            });

        var editService = CreateInvoiceEditServiceWithOverrides(
            taxOrchestrationService: taxOrchestrationMock.Object,
            storeContext: storeContext);

        // Run edit while admin is in "All Stores" mode
        using (storeContext.BeginAllStoresScope())
        {
            var editResult = await editService.EditInvoiceAsync(new EditInvoiceParameters
            {
                InvoiceId = invoice.Id,
                Request = new EditInvoiceDto
                {
                    LineItems = [new EditLineItemDto { Id = lineItem.Id, Quantity = 2 }],
                    EditReason = "Edit Store B invoice from All Stores view"
                }
            });
            editResult.Success.ShouldBeTrue(editResult.ErrorMessage);
        }

        scopeHeldDuringTax.ShouldBe(false, "External tax orchestration ran while an EFCoreScope was still open.");
        observedStoreIdDuringTax.ShouldBe(storeB.Id);
    }

    [Fact]
    public async Task S04_09_UnpaidInvoiceExpiration_MultiUseBulkCouponOverwrittenByLaterInvoice_DecrementsRedemptionCount()
    {
        _fixture.ResetDatabase();

        var checkoutService = _fixture.GetService<ICheckoutService>();
        var checkoutDiscountService = _fixture.GetService<ICheckoutDiscountService>();
        var discountService = _fixture.GetService<IDiscountService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();
        var expirationService = _fixture.GetService<IUnpaidInvoiceExpirationService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("WH", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var root = builder.CreateProductRoot("Sneaker", taxGroup);
        var product = builder.CreateProduct("Sneaker 10", root, 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        await builder.SaveChangesAsync();

        var discountRes = await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Multi-Use Bulk Pool",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "POOLROOT2",
            IsBulkCodePool = true,
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        discountRes.Success.ShouldBeTrue();
        var discount = discountRes.ResultObject!;
        await discountService.ActivateAsync(discount.Id);

        var poolCode = new DiscountCouponCode
        {
            Id = Guid.NewGuid(),
            DiscountId = discount.Id,
            Code = "VIP-MULTI-2",
            BatchName = "Batch1",
            MaxRedemptions = 2,
            RedemptionCount = 0,
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.DiscountCouponCodes.Add(poolCode);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Customer A creates unpaid Invoice #1 redeeming VIP-MULTI-2
        var (basketA, sessionA) = await CreateBasketWithCodeAsync(
            "exp-a@example.com", product, "VIP-MULTI-2", checkoutService, checkoutDiscountService, builder);
        var inv1Res = await invoiceService.CreateOrderFromBasketAsync(basketA, sessionA);
        inv1Res.Success.ShouldBeTrue(string.Join("; ", inv1Res.Messages.Select(m => m.Message)));
        var inv1 = inv1Res.ResultObject!;

        // Customer B creates Invoice #2 redeeming VIP-MULTI-2 (overwriting RedeemedInvoiceId to inv2.Id!)
        var (basketB, sessionB) = await CreateBasketWithCodeAsync(
            "exp-b@example.com", product, "VIP-MULTI-2", checkoutService, checkoutDiscountService, builder);
        var inv2Res = await invoiceService.CreateOrderFromBasketAsync(basketB, sessionB);
        inv2Res.Success.ShouldBeTrue(string.Join("; ", inv2Res.Messages.Select(m => m.Message)));
        var inv2 = inv2Res.ResultObject!;

        _fixture.DbContext.ChangeTracker.Clear();
        var couponBeforeExpire = await _fixture.DbContext.DiscountCouponCodes.AsNoTracking().SingleAsync(c => c.Id == poolCode.Id);
        couponBeforeExpire.RedemptionCount.ShouldBe(2);
        couponBeforeExpire.RedeemedInvoiceId.ShouldBe(inv2.Id);

        // Age Invoice #1 past expiration threshold while marking Invoice #2 paid so only #1 expires
        await _fixture.DbContext.Invoices
            .Where(i => i.Id == inv1.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.DateCreated, DateTime.UtcNow.AddHours(-48)));

        _fixture.DbContext.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = inv2.Id,
            Amount = inv2.Total,
            CurrencyCode = inv2.CurrencyCode,
            PaymentMethod = "Card",
            PaymentProviderAlias = "stripe",
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true,
            CaptureStatus = PaymentCaptureStatus.Captured,
            DateCreated = DateTime.UtcNow
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var expiredCount = await expirationService.ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(1));
        expiredCount.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        var updatedCoupon = await _fixture.DbContext.DiscountCouponCodes.AsNoTracking().SingleAsync(c => c.Id == poolCode.Id);
        updatedCoupon.RedemptionCount.ShouldBe(1);
        updatedCoupon.RedeemedInvoiceId.ShouldBe(inv2.Id);
    }

    [Fact]
    public async Task S04_10_DiscountWithMasterCodeAndBulkPool_MasterCodeSucceedsInCheckoutAndInvoiceEdit()
    {
        _fixture.ResetDatabase();

        var checkoutService = _fixture.GetService<ICheckoutService>();
        var checkoutDiscountService = _fixture.GetService<ICheckoutDiscountService>();
        var discountService = _fixture.GetService<IDiscountService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();
        var invoiceEditService = _fixture.GetService<IInvoiceEditService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("WH", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var root = builder.CreateProductRoot("Tee", taxGroup);
        var product = builder.CreateProduct("Tee M", root, 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        await builder.SaveChangesAsync();

        var discountRes = await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Summer Promo",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "SUMMER10",
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        discountRes.Success.ShouldBeTrue();
        var discount = discountRes.ResultObject!;
        await discountService.ActivateAsync(discount.Id);

        // Generate bulk codes (sets IsBulkCodePool = true while preserving master Code = "SUMMER10")
        var genRes = await discountService.GenerateBulkCouponCodesAsync(new GenerateBulkCouponCodesParameters
        {
            DiscountId = discount.Id,
            Count = 3,
            Prefix = "INF",
            CodeLength = 8
        });
        genRes.Success.ShouldBeTrue();

        // Case 1: Storefront checkout with master code "SUMMER10"
        var (basket, session) = await CreateBasketWithCodeAsync(
            "master-code@example.com", product, "SUMMER10", checkoutService, checkoutDiscountService, builder);
        var orderRes = await invoiceService.CreateOrderFromBasketAsync(basket, session);
        orderRes.Success.ShouldBeTrue(string.Join("; ", orderRes.Messages.Select(m => m.Message)));

        // Case 2: Backoffice invoice edit with master code "SUMMER10"
        var editInvoice = builder.CreateInvoice(total: 100m);
        var editOrder = builder.CreateOrder(editInvoice, warehouse, shippingOption, OrderStatus.Pending);
        builder.CreateLineItem(editOrder, product, quantity: 1, amount: 100m);
        await builder.SaveChangesAsync();

        var editRes = await invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = editInvoice.Id,
            Request = new EditInvoiceDto
            {
                OrderDiscountCodes = ["SUMMER10"],
                EditReason = "Apply master promo code"
            }
        });
        editRes.Success.ShouldBeTrue(editRes.ErrorMessage);

        // All generated pool codes remain untouched at RedemptionCount = 0
        _fixture.DbContext.ChangeTracker.Clear();
        var poolCodes = await _fixture.DbContext.DiscountCouponCodes.AsNoTracking()
            .Where(c => c.DiscountId == discount.Id)
            .ToListAsync();
        poolCodes.Count.ShouldBe(3);
        poolCodes.All(c => c.RedemptionCount == 0).ShouldBeTrue();
    }

    [Fact]
    public async Task S07_16_MultiStoreFallbackWarehouseShippingAndInvoiceNumber_AlwaysRespectStoreBAllowListAndSequence()
    {
        _fixture.ResetDatabase();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var invoiceService = _fixture.GetService<IInvoiceService>();
        var invoiceEditService = _fixture.GetService<IInvoiceEditService>();
        var draftOrderService = _fixture.GetService<IDraftOrderService>();

        // Create two warehouses and assign the lower-sorting Id to Store A, higher-sorting Id to Store B
        // so an unscoped OrderBy(w => w.Id).FirstOrDefaultAsync() would wrongly pick Store A's warehouse!
        var builder = _fixture.CreateDataBuilder();
        var wh1 = builder.CreateWarehouse("Warehouse 1", "US");
        var wh2 = builder.CreateWarehouse("Warehouse 2", "GB");
        var (warehouseA, warehouseB) = wh1.Id.CompareTo(wh2.Id) <= 0 ? (wh1, wh2) : (wh2, wh1);
        var shippingOptionA = builder.CreateShippingOption("US Standard", warehouseA, fixedCost: 5m);
        var shippingOptionB = builder.CreateShippingOption("UK Standard", warehouseB, fixedCost: 4m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var digitalRoot = builder.CreateProductRoot("E-Book", taxGroup);
        digitalRoot.IsDigitalProduct = true;
        var digitalProduct = builder.CreateProduct("E-Book PDF", digitalRoot, price: 15m);
        await builder.SaveChangesAsync();

        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();

        // Create Store B first (ensures default store row is also seeded in MerchelloStores)
        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "uk-b18",
            DisplayName = "UK Store",
            StoreCurrencyCode = "GBP"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;
        (await multiStoreService.SetStoreWarehousesAsync(storeB.Id, restrictWarehousesToAssigned: true, [warehouseB.Id])).Success.ShouldBeTrue();

        var defaultStore = await multiStoreService.GetDefaultStoreAsync();
        defaultStore.ShouldNotBeNull();
        (await multiStoreService.SetStoreWarehousesAsync(defaultStore!.Id, restrictWarehousesToAssigned: true, [warehouseA.Id])).Success.ShouldBeTrue();

        // Seed a high-numbered invoice on Default Store with the same prefix so we prove Store B's sequence stays isolated
        var runtimePrefix = (await storeSettings.GetRuntimeSettingsAsync()).Merchello.InvoiceNumberPrefix;
        var storeAHighInvoice = builder.CreateInvoice(total: 10m);
        storeAHighInvoice.StoreId = defaultStore.Id;
        storeAHighInvoice.InvoiceNumber = $"{runtimePrefix}0099";
        await builder.SaveChangesAsync();

        // 1. Manual order created in Store B scope selects Warehouse B (never Warehouse A)
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, false))
        {
            var manualRes = await invoiceService.CreateManualOrderAsync(new CreateManualOrderDto
            {
                BillingAddress = new AddressDto
                {
                    Name = "UK Customer",
                    Email = "uk-manual@example.com",
                    AddressOne = "10 Downing St",
                    TownCity = "London",
                    PostalCode = "SW1A 2AA",
                    CountryCode = "GB"
                },
                CustomItems =
                [
                    new AddCustomItemDto
                    {
                        Name = "UK Service",
                        Sku = "UK-SVC-1",
                        Price = 50m,
                        Quantity = 1,
                        IsPhysicalProduct = false
                    }
                ]
            }, authorId: null, authorName: "Admin");

            manualRes.Success.ShouldBeTrue(manualRes.ErrorMessage);
            _fixture.DbContext.ChangeTracker.Clear();
            var manualInvoice = await _fixture.DbContext.Invoices
                .Include(i => i.Orders)
                .SingleAsync(i => i.Id == manualRes.Data!.InvoiceId!.Value);
            manualInvoice.StoreId.ShouldBe(storeB.Id);
            manualInvoice.Orders!.Single().WarehouseId.ShouldBe(warehouseB.Id);
            manualInvoice.Orders!.Single().ShippingOptionId.ShouldBe(shippingOptionB.Id);
        }

        // 2. Draft Order created in Store B, converted while in All Stores mode -> uses Warehouse B, UK shipping option, and UK- prefix + Store B sequence!
        Guid draftId;
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, false))
        {
            var createDraftRes = await draftOrderService.CreateAsync(new CreateDraftOrderDto
            {
                CustomerEmail = "uk-draft@example.com",
                BillingAddress = new AddressDto
                {
                    Name = "UK Draft Buyer",
                    Email = "uk-draft@example.com",
                    AddressOne = "22 Baker St",
                    TownCity = "London",
                    PostalCode = "NW1 6XE",
                    CountryCode = "GB"
                },
                ShippingSameAsBilling = true,
                LineItems =
                [
                    new CreateDraftOrderLineItemDto
                    {
                        Name = "Consulting Package",
                        Sku = "CONSULT-1",
                        Quantity = 1,
                        UnitPrice = 200m
                    }
                ]
            });
            createDraftRes.Success.ShouldBeTrue(string.Join("; ", createDraftRes.Messages.Select(m => m.Message)));
            draftId = createDraftRes.ResultObject!.Id;
        }

        using (storeContext.BeginAllStoresScope())
        {
            var convertRes = await draftOrderService.ConvertToInvoiceAsync(new ConvertDraftOrderParameters
            {
                DraftOrderId = draftId,
                PerformedBy = "Admin"
            });
            convertRes.Success.ShouldBeTrue(string.Join("; ", convertRes.Messages.Select(m => m.Message)));
            var convertedInvoice = convertRes.ResultObject!;
            convertedInvoice.StoreId.ShouldBe(storeB.Id);
            // Manual order took 0001 on Store B; draft conversion in All Stores mode must take 0002 (NOT 0100 from Store A!)
            convertedInvoice.InvoiceNumber.ShouldBe($"{runtimePrefix}0002");

            _fixture.DbContext.ChangeTracker.Clear();
            var convertedOrders = await _fixture.DbContext.Orders.AsNoTracking()
                .Where(o => o.InvoiceId == convertedInvoice.Id)
                .ToListAsync();
            convertedOrders.Single().WarehouseId.ShouldBe(warehouseB.Id);
            convertedOrders.Single().ShippingOptionId.ShouldBe(shippingOptionB.Id);
        }

        // 3. InvoiceEditService adding digital product AND non-physical custom item to empty Store B invoices while in All Stores mode -> Warehouse B!
        var emptyDigitalInvoice = builder.CreateInvoice(total: 0m);
        emptyDigitalInvoice.StoreId = storeB.Id;
        var emptyCustomInvoice = builder.CreateInvoice(total: 0m);
        emptyCustomInvoice.StoreId = storeB.Id;
        await builder.SaveChangesAsync();

        using (storeContext.BeginAllStoresScope())
        {
            var digitalEditRes = await invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
            {
                InvoiceId = emptyDigitalInvoice.Id,
                Request = new EditInvoiceDto
                {
                    ProductsToAdd = [new AddProductToOrderDto { ProductId = digitalProduct.Id, Quantity = 1 }],
                    EditReason = "Add digital product to Store B invoice"
                }
            });
            digitalEditRes.Success.ShouldBeTrue(digitalEditRes.ErrorMessage);

            var customEditRes = await invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
            {
                InvoiceId = emptyCustomInvoice.Id,
                Request = new EditInvoiceDto
                {
                    CustomItems =
                    [
                        new AddCustomItemDto
                        {
                            Name = "UK Support Fee",
                            Sku = "UK-FEE",
                            Price = 25m,
                            Quantity = 1,
                            IsPhysicalProduct = false
                        }
                    ],
                    EditReason = "Add non-physical custom item to Store B invoice"
                }
            });
            customEditRes.Success.ShouldBeTrue(customEditRes.ErrorMessage);
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var digitalOrder = await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.InvoiceId == emptyDigitalInvoice.Id);
        digitalOrder.WarehouseId.ShouldBe(warehouseB.Id);

        var customOrder = await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.InvoiceId == emptyCustomInvoice.Id);
        customOrder.WarehouseId.ShouldBe(warehouseB.Id);
        customOrder.ShippingOptionId.ShouldBe(shippingOptionB.Id);
    }

    private static async Task<(Basket Basket, CheckoutSession Session)> CreateBasketWithCodeAsync(
        string email,
        Merchello.Core.Products.Models.Product product,
        string code,
        ICheckoutService checkoutService,
        ICheckoutDiscountService checkoutDiscountService,
        TestDataBuilder builder)
    {
        var basket = checkoutService.CreateBasket("USD", "$");
        basket.BillingAddress = builder.CreateTestAddress(email: email, countryCode: "GB");
        basket.ShippingAddress = builder.CreateTestAddress(email: email, countryCode: "GB");

        await checkoutService.AddToBasketAsync(basket, checkoutService.CreateLineItem(product, 1), "GB");
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var applyRes = await checkoutDiscountService.ApplyDiscountCodeAsync(basket, code, "GB");
        applyRes.Success.ShouldBeTrue(string.Join("; ", applyRes.Messages.Select(m => m.Message)));
        basket = applyRes.ResultObject!;
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var init = await checkoutService.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = "GB",
            AutoSelectShipping = true,
            Email = email
        });
        init.Success.ShouldBeTrue(string.Join("; ", init.Messages.Select(m => m.Message)));
        var group = init.ResultObject!.GroupingResult.Groups.First();

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress,
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [group.GroupId] = group.AvailableShippingOptions.First().SelectionKey
            }
        };

        return (init.ResultObject.Basket, session);
    }

    private InvoiceEditService CreateInvoiceEditServiceWithOverrides(
        IDiscountEngine? discountEngine = null,
        ITaxOrchestrationService? taxOrchestrationService = null,
        IStoreContext? storeContext = null)
    {
        return new InvoiceEditService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IShippingService>(),
            _fixture.GetService<IShippingProviderManager>(),
            _fixture.GetService<IInventoryService>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<ILineItemService>(),
            _fixture.GetService<ITaxService>(),
            _fixture.GetService<ITaxProviderManager>(),
            _fixture.GetService<IOrderGroupingStrategyResolver>(),
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<BasketFactory>(),
            _fixture.GetService<OrderFactory>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<InvoiceEditService>.Instance,
            discountEngine: discountEngine ?? _fixture.GetService<IDiscountEngine>(),
            discountService: _fixture.GetService<IDiscountService>(),
            taxOrchestrationService: taxOrchestrationService ?? _fixture.GetService<ITaxOrchestrationService>(),
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            productService: _fixture.GetService<IProductService>(),
            paymentService: _fixture.GetService<IPaymentService>(),
            notificationPublisher: _fixture.GetService<IMerchelloNotificationPublisher>(),
            shippingCostResolver: _fixture.GetService<IShippingCostResolver>(),
            warehouseService: _fixture.GetService<IWarehouseService>(),
            priceResolutionService: _fixture.GetService<IPriceResolutionService>(),
            storeContext: storeContext ?? _fixture.GetService<IStoreContext>());
    }
}
