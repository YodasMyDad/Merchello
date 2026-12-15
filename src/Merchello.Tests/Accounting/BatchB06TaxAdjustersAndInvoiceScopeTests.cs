using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Providers.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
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
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// Regression tests for Audit Batch B06 covering:
/// - S03-02: Proportional shipping net weights using HomeTaxRate under PricesIncludeTax && EnableCrossBorderDynamicVat
/// - S03-04: Basket vs. Invoice calculation parity for negative non-taxable IPriceAdjuster under net pricing
/// - XB-03: Preserving post-tax IAmountAdjuster deltas across InvoiceEditService &amp; InvoiceService recalculations
/// - S07-01 &amp; S07-02: Store-scope enforcement, cross-store discount check, and InvoiceAggregateChangedNotification in ApplyPromotionalDiscountAsync
/// </summary>
[Collection("Integration Tests")]
public class BatchB06TaxAdjustersAndInvoiceScopeTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public BatchB06TaxAdjustersAndInvoiceScopeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public void S03_02_CrossBorderDynamicVat_ProportionalShippingWeight_UsesHomeTaxRateNotDestinationTaxRate()
    {
        var taxCalculationService = _fixture.GetService<ITaxCalculationService>();
        var lineItemService = _fixture.GetService<ILineItemService>();

        // Item A: £120 home-gross @ 20% home VAT -> £100 true net, taxed at 10% destination VAT
        // Item B: £100 home-gross @ 0% home VAT -> £100 true net, taxed at 25% destination VAT
        // Expected net-weighted proportional destination shipping rate: (100 * 10% + 100 * 25%) / 200 = 17.50%
        // (Buggy destination-rate weighting gave: (109.091 * 10% + 80 * 25%) / 189.091 = 16.35%)
        var taxResult = taxCalculationService.CalculateOrderTax(new OrderTaxInput
        {
            TaxableItems =
            [
                new TaxableItemWithDiscounts
                {
                    ItemTotal = 120m,
                    Quantity = 1,
                    IsTaxable = true,
                    TaxRate = 10m,
                    HomeTaxRate = 20m
                },
                new TaxableItemWithDiscounts
                {
                    ItemTotal = 100m,
                    Quantity = 1,
                    IsTaxable = true,
                    TaxRate = 25m,
                    HomeTaxRate = 0m
                }
            ],
            TotalTaxableAmount = 220m,
            ShippingAmount = 12.00m, // £12 home-gross @ 10% proportional home rate ((100*20 + 100*0)/200 = 10%) -> £10.91 base net
            IsShippingTaxable = true,
            ShippingTaxRate = null, // proportional
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            EnableCrossBorderDynamicVat = true
        }, "GBP");

        // Base net shipping = Round(12.00 / 1.10) = 10.91; at 17.50% destination rate -> Round(10.91 * 0.175) = 1.91
        // (Under buggy 16.35% rate, Round(10.91 * 0.1635) = 1.78)
        taxResult.ShippingTax.ShouldBe(1.91m);

        var tgA = Guid.NewGuid();
        var tgB = Guid.NewGuid();
        var lineA = LineItemFactory.CreateCustomLineItem(Guid.Empty, "Item A", "A", 120m, 0m, 1, isTaxable: true, taxRate: 10m);
        lineA.LineItemType = LineItemType.Product;
        lineA.TaxGroupId = tgA;
        var lineB = LineItemFactory.CreateCustomLineItem(Guid.Empty, "Item B", "B", 100m, 0m, 1, isTaxable: true, taxRate: 25m);
        lineB.LineItemType = LineItemType.Product;
        lineB.TaxGroupId = tgB;

        var calcResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [lineA, lineB],
            ShippingAmount = 12.00m,
            CurrencyCode = "GBP",
            IsShippingTaxable = true,
            ShippingTaxRate = null,
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            EnableCrossBorderDynamicVat = true,
            HomeTaxRatesByGroup = new Dictionary<Guid, decimal>
            {
                [tgA] = 20m,
                [tgB] = 0m
            }
        });

        calcResult.EffectiveShippingTaxRate.ShouldNotBeNull();
        Math.Round(calcResult.EffectiveShippingTaxRate!.Value, 2).ShouldBe(17.50m);
    }

    [Fact]
    public async Task S03_04_NegativeNonTaxablePriceAdjuster_UnderNetPricing_MatchesBetweenBasketAndInvoice()
    {
        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevPricesInc = runtime.Merchello.PricesIncludeTax;
        var prevCurrency = runtime.Merchello.StoreCurrencyCode;

        try
        {
            runtime.Merchello.PricesIncludeTax = false;
            runtime.Merchello.StoreCurrencyCode = "USD";

            var builder = _fixture.CreateDataBuilder();
            var warehouse = builder.CreateWarehouse("US Warehouse", "US");
            var shippingOption = builder.CreateShippingOption("Free Shipping", warehouse, fixedCost: 0m);
            var taxGroup = builder.CreateTaxGroup("VAT 20%", 20m);
            var productType = builder.CreateProductType("Goods", "goods");
            var root = builder.CreateProductRoot("Test Widget", taxGroup, productType);
            var product = builder.CreateProduct("Test Widget", root, price: 100m);
            builder.AddWarehouseToProductRoot(root, warehouse);
            builder.CreateProductWarehouse(product, warehouse, stock: 50);
            await builder.SaveChangesAsync();

            var pipelineMock = new Mock<IPriceAdjusterPipeline>();
            pipelineMock
                .Setup(p => p.ApplyPriceAdjustersAsync(It.IsAny<PriceAdjusterContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                [
                    new PriceAdjustment
                    {
                        AdjusterAlias = "loyalty-credit",
                        Name = "Loyalty Credit",
                        Amount = -10m,
                        IsTaxable = false
                    }
                ]);
            pipelineMock
                .Setup(p => p.ApplyAmountAdjustersAsync(It.IsAny<PriceAdjusterContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);

            var basketCalc = new BasketCalculationService(
                _fixture.GetService<ILineItemService>(),
                _fixture.GetService<IShippingQuoteService>(),
                _fixture.GetService<IExchangeRateCache>(),
                _fixture.GetService<ICurrencyService>(),
                Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", PricesIncludeTax = false }),
                NullLogger<BasketCalculationService>.Instance,
                taxProviderManager: _fixture.GetService<ITaxProviderManager>(),
                taxService: _fixture.GetService<ITaxService>(),
                taxOrchestrationService: _fixture.GetService<ITaxOrchestrationService>(),
                storeSettingsService: storeSettings,
                shippingProviderManager: _fixture.GetService<IShippingProviderManager>(),
                customerService: _fixture.GetService<ICustomerService>(),
                warehouseService: _fixture.GetService<IWarehouseService>(),
                priceAdjusterPipeline: pipelineMock.Object);

            var invoiceService = CreateInvoiceService(priceAdjusterPipeline: pipelineMock.Object);

            var basket = new Basket
            {
                Id = Guid.NewGuid(),
                Currency = "USD",
                CurrencySymbol = "$",
                BillingAddress = CreateUsAddress("jane.b06@example.com"),
                ShippingAddress = CreateUsAddress("jane.b06@example.com"),
                LineItems =
                [
                    new LineItem
                    {
                        Id = Guid.NewGuid(),
                        ProductId = product.Id,
                        Sku = product.Sku,
                        Name = product.Name,
                        LineItemType = LineItemType.Product,
                        Quantity = 1,
                        Amount = 100m,
                        IsTaxable = true,
                        TaxRate = 20m,
                        TaxGroupId = taxGroup.Id
                    }
                ]
            };

            await basketCalc.CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = basket,
                CountryCode = "US",
                ShippingAmountOverride = 0m
            });

            // Capture BasketCalculationService outputs before CreateOrderFromBasketAsync (which runs fixture's default CheckoutDiscountService)
            var basketDiscount = basket.Discount;
            var basketAdjustedSubTotal = basket.AdjustedSubTotal;
            var basketTax = basket.Tax;
            var basketTotal = basket.Total;

            var session = new CheckoutSession
            {
                BasketId = basket.Id,
                BillingAddress = CreateUsAddress("jane.b06@example.com"),
                ShippingAddress = CreateUsAddress("jane.b06@example.com"),
                SelectedShippingOptions = new Dictionary<Guid, string>
                {
                    [warehouse.Id] = $"so:{shippingOption.Id}"
                }
            };

            var createRes = await invoiceService.CreateOrderFromBasketAsync(basket, session);
            createRes.Success.ShouldBeTrue(string.Join("; ", createRes.Messages.Select(m => m.Message)));
            var invoice = createRes.ResultObject!;

            // Both Basket and Invoice MUST agree across every field:
            // SubTotal = 100, Discount = 10, AdjustedSubTotal = 90, Tax = 20 (untouched by !IsTaxable credit), Total = 110
            basketDiscount.ShouldBe(10.00m);
            basketAdjustedSubTotal.ShouldBe(90.00m);
            basketTax.ShouldBe(20.00m);
            basketTotal.ShouldBe(110.00m);

            invoice.Discount.ShouldBe(basketDiscount);
            invoice.AdjustedSubTotal.ShouldBe(basketAdjustedSubTotal);
            invoice.Tax.ShouldBe(basketTax);
            invoice.Total.ShouldBe(basketTotal);
        }
        finally
        {
            runtime.Merchello.PricesIncludeTax = prevPricesInc;
            runtime.Merchello.StoreCurrencyCode = prevCurrency;
        }
    }

    [Fact]
    public async Task XB_03_PostTaxAmountAdjuster_IsPreservedAcrossInvoiceEditPreview_Edit_AndPromotionalDiscount()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("US Warehouse", "US");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("Zero Tax", 0m);
        var productType = builder.CreateProductType("Goods", "goods");
        var root = builder.CreateProductRoot("Widget", taxGroup, productType);
        var productA = builder.CreateProduct("Widget A", root, price: 50m);
        var productB = builder.CreateProduct("Widget B", root, price: 20m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(productA, warehouse, stock: 50);
        builder.CreateProductWarehouse(productB, warehouse, stock: 50);
        await builder.SaveChangesAsync();

        var discount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Ten Off",
            Status = DiscountStatus.Active,
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "TENOFFB06",
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            StartsAt = DateTime.UtcNow.AddDays(-1)
        };
        _fixture.DbContext.Discounts.Add(discount);
        await _fixture.DbContext.SaveChangesAsync();

        var pipelineMock = new Mock<IPriceAdjusterPipeline>();
        pipelineMock
            .Setup(p => p.ApplyPriceAdjustersAsync(It.IsAny<PriceAdjusterContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        pipelineMock
            .Setup(p => p.ApplyAmountAdjustersAsync(It.IsAny<PriceAdjusterContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new PriceAdjustment
                {
                    AdjusterAlias = "charity-roundup",
                    Name = "Charity Round-Up",
                    Amount = 1.50m,
                    IsTaxable = false,
                    IsPostTax = true
                }
            ]);

        var invoiceService = CreateInvoiceService(priceAdjusterPipeline: pipelineMock.Object);
        var invoiceEditService = _fixture.GetService<IInvoiceEditService>();

        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "USD",
            CurrencySymbol = "$",
            BillingAddress = CreateUsAddress("charity@example.com"),
            ShippingAddress = CreateUsAddress("charity@example.com"),
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = productA.Id,
                    Sku = productA.Sku,
                    Name = productA.Name,
                    LineItemType = LineItemType.Product,
                    Quantity = 1,
                    Amount = 50m,
                    IsTaxable = false,
                    TaxRate = 0m,
                    TaxGroupId = taxGroup.Id
                }
            ]
        };

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = CreateUsAddress("charity@example.com"),
            ShippingAddress = CreateUsAddress("charity@example.com"),
            SelectedShippingOptions = new Dictionary<Guid, string> { [warehouse.Id] = $"so:{shippingOption.Id}" }
        };

        var created = await invoiceService.CreateOrderFromBasketAsync(basket, session);
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        var invoice = created.ResultObject!;
        invoice.Total.ShouldBe(51.50m); // 50.00 + 1.50 post-tax charity round-up

        // 1. GetInvoiceForEditAsync preserves +1.50
        var forEdit = await invoiceEditService.GetInvoiceForEditAsync(invoice.Id);
        forEdit.ShouldNotBeNull();
        forEdit.Total.ShouldBe(51.50m);

        // 2. PreviewInvoiceEditAsync adding $20 item (exact path used by PostPurchaseUpsellService) yields 71.50 (delta = 20.00, not 18.50)
        var editRequest = new EditInvoiceDto
        {
            ProductsToAdd =
            [
                new AddProductToOrderDto
                {
                    ProductId = productB.Id,
                    Quantity = 1,
                    WarehouseId = warehouse.Id
                }
            ]
        };
        var preview = await invoiceEditService.PreviewInvoiceEditAsync(invoice.Id, editRequest);
        preview.ShouldNotBeNull();
        preview.Total.ShouldBe(71.50m);
        (preview.Total - invoice.Total).ShouldBe(20.00m);

        // 3. EditInvoiceAsync persists 71.50
        var editRes = await invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = editRequest,
            AuthorName = "Test"
        });
        editRes.Success.ShouldBeTrue(editRes.ErrorMessage);
        var afterEdit = await invoiceService.GetInvoiceAsync(invoice.Id);
        afterEdit!.Total.ShouldBe(71.50m);

        // 4. ApplyPromotionalDiscountAsync ($10 off) preserves +1.50 -> 61.50 (not 60.00)
        var promoRes = await invoiceService.ApplyPromotionalDiscountAsync(new ApplyPromotionalDiscountParameters
        {
            InvoiceId = invoice.Id,
            DiscountId = discount.Id,
            AuthorName = "Admin"
        });
        promoRes.Success.ShouldBeTrue(string.Join("; ", promoRes.Messages.Select(m => m.Message)));
        promoRes.ResultObject!.Total.ShouldBe(61.50m);

        // 5. Legacy fallback: invoice with only AppliedPriceAdjustments JSON (no PostTaxAdjustmentsAmount key)
        var legacyInvoice = new Invoice
        {
            CurrencyCode = "EUR",
            StoreCurrencyCode = "USD",
            PricingExchangeRate = 1.25m, // 1 EUR = 1.25 USD -> $2.50 USD / 1.25 = €2.00 EUR
            ExtendedData = new Dictionary<string, object>
            {
                ["AppliedPriceAdjustments"] = JsonSerializer.Serialize(new List<PriceAdjustment>
                {
                    new() { AdjusterAlias = "pre", Name = "Pre", Amount = -5m, IsPostTax = false },
                    new() { AdjusterAlias = "post", Name = "Post", Amount = 2.50m, IsPostTax = true }
                })
            }
        };
        InvoicePostTaxAdjustmentHelper.GetPostTaxAdjustmentsDelta(legacyInvoice, _fixture.GetService<ICurrencyService>())
            .ShouldBe(2.00m);
    }

    [Fact]
    public async Task S07_01_And_S07_02_ApplyPromotionalDiscountAsync_EnforcesStoreScopeAndPublishesAggregateChanged()
    {
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();

        var defaultStore = new MerchelloStore
        {
            Id = Guid.NewGuid(),
            StoreKey = "default",
            DisplayName = "Default",
            IsDefault = true,
            IsActive = true
        };
        _fixture.DbContext.MerchelloStores.Add(defaultStore);
        await _fixture.DbContext.SaveChangesAsync();

        var storeA = (await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-a-b06",
            DisplayName = "Store A"
        })).ResultObject!;
        var storeB = (await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-b06",
            DisplayName = "Store B"
        })).ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("WH", "US");
        var shippingOption = builder.CreateShippingOption("Std", warehouse, 0m);

        var invoiceB = builder.CreateInvoice(customerEmail: "storeb@example.com", total: 100m);
        invoiceB.StoreId = storeB.Id;
        var orderB = builder.CreateOrder(invoiceB, warehouse, shippingOption, OrderStatus.Pending);
        orderB.StoreId = storeB.Id;
        var li = builder.CreateLineItem(orderB, name: "Item B", quantity: 1, amount: 100m, isTaxable: false, taxRate: 0m);
        li.LineItemType = LineItemType.Product;
        await builder.SaveChangesAsync();

        var discountA = new Discount
        {
            Id = Guid.NewGuid(),
            StoreId = storeA.Id,
            Name = "Store A Promo",
            Status = DiscountStatus.Active,
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "STOREA15",
            ValueType = DiscountValueType.FixedAmount,
            Value = 15m,
            StartsAt = DateTime.UtcNow.AddDays(-1)
        };
        var discountB = new Discount
        {
            Id = Guid.NewGuid(),
            StoreId = storeB.Id,
            Name = "Store B Promo",
            Status = DiscountStatus.Active,
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "STOREB20",
            ValueType = DiscountValueType.FixedAmount,
            Value = 20m,
            StartsAt = DateTime.UtcNow.AddDays(-1)
        };
        _fixture.DbContext.Discounts.AddRange(discountA, discountB);
        await _fixture.DbContext.SaveChangesAsync();

        var publishedNotifications = new List<InvoiceAggregateChangedNotification>();
        var notifierMock = new Mock<IMerchelloNotificationPublisher>();
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<InvoiceAggregateChangedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<InvoiceAggregateChangedNotification, CancellationToken>((n, _) => publishedNotifications.Add(n))
            .Returns(Task.CompletedTask);

        var invoiceService = CreateInvoiceService(notificationPublisher: notifierMock.Object);

        // 1. In All-Stores mode, Store A's discount MUST be rejected against Store B's invoice (S07-01)
        using (storeContext.BeginAllStoresScope())
        {
            var crossStoreRes = await invoiceService.ApplyPromotionalDiscountAsync(new ApplyPromotionalDiscountParameters
            {
                InvoiceId = invoiceB.Id,
                DiscountId = discountA.Id,
                AuthorName = "Admin"
            });

            crossStoreRes.Success.ShouldBeFalse();
            publishedNotifications.ShouldBeEmpty();
        }

        // Verify zero DiscountUsage rows were inserted for discountA
        await using (var verifyDb = _fixture.CreateDbContext())
        {
            (await verifyDb.DiscountUsages.CountAsync(u => u.DiscountId == discountA.Id)).ShouldBe(0);
        }

        // 2. Scoped strictly to Store A, applying ANY discount against Store B's invoice MUST fail (S07-01)
        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var wrongScopeRes = await invoiceService.ApplyPromotionalDiscountAsync(new ApplyPromotionalDiscountParameters
            {
                InvoiceId = invoiceB.Id,
                DiscountId = discountB.Id,
                AuthorName = "Admin"
            });

            wrongScopeRes.Success.ShouldBeFalse();
            publishedNotifications.ShouldBeEmpty();
        }

        // 3. In All-Stores mode, Store B's own discount against Store B's invoice succeeds and publishes InvoiceAggregateChangedNotification (S07-02)
        using (storeContext.BeginAllStoresScope())
        {
            var validRes = await invoiceService.ApplyPromotionalDiscountAsync(new ApplyPromotionalDiscountParameters
            {
                InvoiceId = invoiceB.Id,
                DiscountId = discountB.Id,
                AuthorName = "Admin"
            });

            validRes.Success.ShouldBeTrue(string.Join("; ", validRes.Messages.Select(m => m.Message)));
            validRes.ResultObject!.Total.ShouldBe(80m);
            publishedNotifications.Count.ShouldBe(1);
            publishedNotifications[0].Invoice.Id.ShouldBe(invoiceB.Id);
            publishedNotifications[0].ChangeType.ShouldBe(AggregateChangeType.Updated);
            publishedNotifications[0].Source.ShouldBe(AggregateChangeSource.Invoice);
        }
    }

    private static Address CreateUsAddress(string email) =>
        new()
        {
            Name = "Test Buyer",
            Email = email,
            AddressOne = "100 Main St",
            TownCity = "New York",
            PostalCode = "10001",
            CountryCode = "US",
            Country = "United States"
        };

    private InvoiceService CreateInvoiceService(
        IPriceAdjusterPipeline? priceAdjusterPipeline = null,
        IMerchelloNotificationPublisher? notificationPublisher = null) =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IShippingService>(),
            _fixture.GetService<IShippingCostResolver>(),
            _fixture.GetService<IShippingProviderManager>(),
            _fixture.GetService<IInventoryService>(),
            _fixture.GetService<IOrderStatusHandler>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICustomerService>(),
            new Lazy<ICheckoutDiscountService>(() => _fixture.GetService<ICheckoutDiscountService>()),
            notificationPublisher ?? _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<ILineItemService>(),
            _fixture.GetService<IDiscountService>(),
            _fixture.GetService<ITaxProviderManager>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<OrderFactory>(),
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<AddressFactory>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            NullLogger<InvoiceService>.Instance,
            taxOrchestrationService: _fixture.GetService<ITaxOrchestrationService>(),
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            discountEngine: _fixture.GetService<IDiscountEngine>(),
            taxService: _fixture.GetService<ITaxService>(),
            warehouseService: _fixture.GetService<IWarehouseService>(),
            storeContext: _fixture.GetService<IStoreContext>(),
            priceAdjusterPipeline: priceAdjusterPipeline);
}
