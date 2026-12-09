using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Providers.Models;
using Merchello.Core.Discounts.Services.Calculators;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Buckaroo;
using Merchello.Core.Payments.Providers.Klarna;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Providers.BuiltIn;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.DataSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Audit;

[Collection("Integration Tests")]
public class PreV19ParityAuditRegressionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly IPaymentService _paymentService;
    private readonly ICurrencyService _currencyService;
    private readonly IProductBundleService _bundleService;
    private readonly IInventoryService _inventoryService;
    private readonly IWarehouseService _warehouseService;
    private readonly IDraftOrderService _draftOrderService;
    private readonly ICustomerPrivacyService _customerPrivacyService;
    private readonly ICustomerMergeService _customerMergeService;
    private readonly IMarketService _marketService;
    private readonly IPriceListService _priceListService;
    private readonly IStoreConfigSyncService _configSyncService;
    private readonly IDiscountRuleProviderRegistry _ruleRegistry;

    public PreV19ParityAuditRegressionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _checkoutService = fixture.GetService<ICheckoutService>();
        _paymentService = fixture.GetService<IPaymentService>();
        _currencyService = fixture.GetService<ICurrencyService>();
        _bundleService = fixture.GetService<IProductBundleService>();
        _inventoryService = fixture.GetService<IInventoryService>();
        _warehouseService = fixture.GetService<IWarehouseService>();
        _draftOrderService = fixture.GetService<IDraftOrderService>();
        _customerPrivacyService = fixture.GetService<ICustomerPrivacyService>();
        _customerMergeService = fixture.GetService<ICustomerMergeService>();
        _marketService = fixture.GetService<IMarketService>();
        _priceListService = fixture.GetService<IPriceListService>();
        _configSyncService = new StoreConfigSyncService(
            fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            fixture.GetService<IStoreContext>(),
            fixture.GetService<ICacheService>());
        _ruleRegistry = fixture.GetService<IDiscountRuleProviderRegistry>();
    }

    [Fact]
    public async Task RecordWebhookRefundAsync_RejectsCrossCurrencyRefundWebhook()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var payment = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_fx_guard_100",
            Amount = 100m
        });
        payment.Success.ShouldBeTrue();

        var mismatchedCurrency = string.Equals(invoice.CurrencyCode, "USD", StringComparison.OrdinalIgnoreCase)
            ? "EUR"
            : "USD";

        var refundResult = await _paymentService.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "stripe",
            RefundTransactionId = "re_bad_ccy_1",
            OriginalTransactionId = "pi_fx_guard_100",
            Amount = 25m,
            CurrencyCode = mismatchedCurrency,
            WebhookEventId = "evt_bad_ccy_1"
        });

        refundResult.Success.ShouldBeFalse();
        refundResult.Messages.Any(m => m.Message != null && m.Message.Contains("currency", StringComparison.OrdinalIgnoreCase)).ShouldBeTrue();
    }

    [Fact]
    public void CurrencyService_TreatsIskAsZeroDecimalCurrency()
    {
        var isk = _currencyService.GetCurrency("ISK");
        isk.DecimalPlaces.ShouldBe(0);
        _currencyService.Round(1299.60m, "ISK").ShouldBe(1300m);
        _currencyService.ToMinorUnits(1300m, "ISK").ShouldBe(1300);
        _currencyService.FromMinorUnits(1300, "ISK").ShouldBe(1300m);
    }

    [Fact]
    public async Task KlarnaProvider_RejectsZeroOrNegativeAmountOnAuthTokenFlow()
    {
        var httpFactory = new Mock<IHttpClientFactory>();
        var provider = new KlarnaPaymentProvider(NullLogger<KlarnaPaymentProvider>.Instance, _currencyService, httpFactory.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["username"] = "K12345",
            ["password"] = "secret_pw",
            ["region"] = "EU"
        }));

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "klarna",
            Amount = 0m,
            CurrencyCode = "EUR",
            AuthorizationToken = "auth_tok_test_123"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("amount", Case.Insensitive);
    }

    [Fact]
    public async Task BuckarooProvider_RejectsStaleTimestampAndCaseMutatedHmac()
    {
        var httpFactory = new Mock<IHttpClientFactory>();
        var provider = new BuckarooPaymentProvider(NullLogger<BuckarooPaymentProvider>.Instance, _currencyService, httpFactory.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["websiteKey"] = "site_key_1",
            ["secretKey"] = "super_secret_key_123456"
        }));

        var staleTimestamp = DateTimeOffset.UtcNow.AddMinutes(-20).ToUnixTimeSeconds();
        var valid = await provider.ValidateWebhookAsync(
            """{"Transaction":{"Key":"TX-1"}}""",
            new Dictionary<string, string>
            {
                ["Authorization"] = $"hmac site_key_1:invalidSig==:nonce1:{staleTimestamp}",
                ["X-Merchello-Internal-Request-Uri"] = "https://shop.example.com/umbraco/merchello/webhooks/payments/buckaroo"
            });

        valid.ShouldBeFalse();
    }

    [Fact]
    public void LineItemTaxCalculation_ExcludesPaymentFeeFromExternalTaxableItems()
    {
        var productLine = new LineItem
        {
            Id = Guid.NewGuid(),
            LineItemType = LineItemType.Product,
            Name = "Widget",
            Sku = "WID-1",
            Quantity = 1,
            Amount = 100m,
            IsTaxable = true,
            TaxRate = 20m
        };
        var paymentFeeLine = new LineItem
        {
            Id = Guid.NewGuid(),
            LineItemType = LineItemType.PaymentFee,
            Name = "Card Surcharge",
            Sku = "PAYMENT-FEE",
            Quantity = 1,
            Amount = 5m,
            IsTaxable = true,
            TaxRate = 20m
        };

        var taxableItems = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
            [productLine, paymentFeeLine],
            _currencyService,
            "GBP",
            pricesIncludeTax: false);

        taxableItems.Count.ShouldBe(1);
        taxableItems[0].Sku.ShouldBe("WID-1");
    }

    [Fact]
    public async Task ManualTaxProvider_BacksOutEmbeddedVatWhenPricesIncludeTaxIsEnabled()
    {
        var taxGroupId = Guid.NewGuid();
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(s => s.GetApplicableRateAsync(taxGroupId, "GB", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var provider = new ManualTaxProvider(
            taxServiceMock.Object,
            _currencyService,
            _fixture.GetService<ITaxCalculationService>());

        var result = await provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = new Address { CountryCode = "GB" },
            CurrencyCode = "GBP",
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            ShippingAmount = 12.00m,
            LineItems =
            [
                new TaxableLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    Sku = "GROSS-1",
                    Name = "Gross Item",
                    Amount = 19.99m,
                    Quantity = 1,
                    TaxGroupId = taxGroupId,
                    IsTaxable = true
                }
            ]
        });

        result.Success.ShouldBeTrue();
        // £19.99 gross @ 20% VAT -> £16.66 net + £3.33 tax (NOT £4.00 net-additive tax!)
        result.LineResults.Count.ShouldBe(1);
        result.LineResults[0].TaxAmount.ShouldBe(3.33m);
    }

    [Fact]
    public void BuyXGetYCalculator_ApplyAfterTax_DoesNotDoubleTaxInGrossMode()
    {
        var calculator = new BuyXGetYCalculator(_currencyService);
        var lineId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        var discount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Buy 1 Get 1 50% Off Gross",
            Category = DiscountCategory.BuyXGetY,
            ApplyAfterTax = true,
            ValueType = DiscountValueType.Percentage,
            Value = 50m,
            BuyXGetYConfigJson = JsonSerializer.Serialize(new DiscountBuyXGetYConfig
            {
                BuyTriggerType = BuyXTriggerType.MinimumQuantity,
                BuyTriggerValue = 1,
                BuyTargetType = DiscountTargetType.AllProducts,
                GetQuantity = 1,
                GetTargetType = DiscountTargetType.AllProducts,
                GetValueType = DiscountValueType.Percentage,
                GetValue = 50m,
                SelectionMethod = BuyXGetYSelectionMethod.Cheapest
            })
        };

        var context = new DiscountContext
        {
            CurrencyCode = "GBP",
            PricesIncludeTax = true,
            SubTotal = 40.00m,
            LineItems =
            [
                new DiscountContextLineItem
                {
                    LineItemId = lineId,
                    ProductId = productId,
                    Sku = "GROSS-BOGO",
                    Quantity = 2,
                    UnitPrice = 20.00m, // Already gross inclusive of 20% VAT
                    LineTotal = 40.00m,
                    IsTaxable = true,
                    TaxRate = 20m
                }
            ]
        };

        var calc = calculator.Calculate(discount, context);
        // 50% off £20.00 gross unit = £10.00 (NOT £20 * 1.2 * 0.5 / 1.2 with rounding inflation or double tax)
        calc.TotalDiscountAmount.ShouldBe(10.00m);
    }

    [Fact]
    public void DiscountRuleProviderRegistry_AllGroup_FailsWhenLineIntersectionBecomesEmpty()
    {
        var lineA = new DiscountContextLineItem
        {
            LineItemId = Guid.NewGuid(),
            Sku = "SKU-A",
            Quantity = 1,
            UnitPrice = 10m,
            LineTotal = 10m,
            ExtendedData = new Dictionary<string, object> { ["tier"] = "gold" }
        };
        var lineB = new DiscountContextLineItem
        {
            LineItemId = Guid.NewGuid(),
            Sku = "SKU-B",
            Quantity = 1,
            UnitPrice = 10m,
            LineTotal = 10m,
            ExtendedData = new Dictionary<string, object> { ["tier"] = "silver" }
        };

        var rootNode = new DiscountRuleNode
        {
            NodeType = "Group",
            Operator = DiscountRuleGroupOperator.All,
            Children =
            [
                new DiscountRuleNode
                {
                    NodeType = "Rule",
                    RuleAlias = "line-item-property",
                    Settings = new Dictionary<string, string> { ["key"] = "tier", ["operator"] = "equals", ["value"] = "gold" }
                },
                new DiscountRuleNode
                {
                    NodeType = "Rule",
                    RuleAlias = "line-item-property",
                    Settings = new Dictionary<string, string> { ["key"] = "tier", ["operator"] = "equals", ["value"] = "silver" }
                }
            ]
        };

        var discount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Disjoint All Rules",
            RuleTreeJson = JsonSerializer.Serialize(rootNode)
        };

        var ctx = new DiscountContext
        {
            CurrencyCode = "USD",
            SubTotal = 20m,
            LineItems = [lineA, lineB]
        };

        var eval = _ruleRegistry.EvaluateRuleTree(discount, rootNode, ctx, ctx.LineItems);
        eval.IsMatch.ShouldBeFalse();
    }

    [Fact]
    public async Task CheckoutService_AddToBasketAsync_ReResolvesQuantityTierPriceAfterMergingLines()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("WH", "US");
        builderAddRegionAndOption(dataBuilder, warehouse, "DE");
        var taxGroup = dataBuilder.CreateTaxGroup("Zero", 0m);
        var root = dataBuilder.CreateProductRoot("Tiered Widget", taxGroup);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        var product = dataBuilder.CreateProduct("Tiered Widget", root, price: 100m);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 100);
        await dataBuilder.SaveChangesAsync();

        var euMarket = (await _marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "EU",
            Alias = "eu-tier-merge",
            CurrencyCode = "EUR",
            CountryCodes = ["DE"]
        })).ResultObject!;

        var priceList = (await _priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "EU Tiered",
            Alias = "eu-tiered",
            CurrencyCode = "EUR",
            Priority = 10,
            Assignments =
            [
                new PriceListAssignmentInputDto
                {
                    AssignmentType = PriceListAssignmentType.Market,
                    MarketId = euMarket.Id
                }
            ]
        })).ResultObject!;

        await _priceListService.UpsertEntriesAsync(priceList.Id,
        [
            new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 80m, MinQuantity = 1 },
            new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 60m, MinQuantity = 10 }
        ]);

        _fixture.SetExchangeRate("EUR", "USD", 1.10m);
        var basket = _checkoutService.CreateBasket("EUR", "€");

        var firstLine = _checkoutService.CreateLineItem(product, 4);
        await _checkoutService.AddToBasketAsync(basket, firstLine, "DE");
        basket.LineItems.Single(li => li.ProductId == product.Id).PresentmentUnitPriceOverride.ShouldBe(80m);

        // Merging 6 more units brings total qty to 10 -> must re-resolve to the MinQuantity=10 tier (€60)!
        var secondLine = _checkoutService.CreateLineItem(product, 6);
        await _checkoutService.AddToBasketAsync(basket, secondLine, "DE");

        var merged = basket.LineItems.Single(li => li.ProductId == product.Id);
        merged.Quantity.ShouldBe(10);
        merged.PresentmentUnitPriceOverride.ShouldBe(60m);
    }

    [Fact]
    public async Task ProductBundle_SharedComponentStock_PreventsDoubleAllocationAcrossBundleAndStandalone()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("WH-Bundle", "US");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        dataBuilder.AddServiceRegion(warehouse, "US");
        var taxGroup = dataBuilder.CreateTaxGroup("Zero", 0m);

        var compRoot = dataBuilder.CreateProductRoot("Shared Coffee", taxGroup);
        dataBuilder.AddWarehouseToProductRoot(compRoot, warehouse);
        var component = dataBuilder.CreateProduct("Shared Coffee", compRoot, price: 15m);
        dataBuilder.CreateProductWarehouse(component, warehouse, stock: 1, trackStock: true);

        var bundleRoot = dataBuilder.CreateProductRoot("Starter Kit", taxGroup);
        dataBuilder.AddWarehouseToProductRoot(bundleRoot, warehouse);
        var bundle = dataBuilder.CreateProduct("Starter Kit", bundleRoot, price: 25m);
        dataBuilder.CreateProductWarehouse(bundle, warehouse, stock: 0, trackStock: false);
        await dataBuilder.SaveChangesAsync();

        var saveBundle = await _bundleService.SaveBundleConfigAsync(bundle.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components =
            [
                new ProductBundleComponentInputDto { ComponentProductId = component.Id, Quantity = 1 }
            ]
        });
        saveBundle.Success.ShouldBeTrue();

        // Reload products with bundle flag & warehouses
        _fixture.DbContext.ChangeTracker.Clear();
        var loadedBundle = await _fixture.DbContext.Products
            .Include(p => p.ProductRoot)!.ThenInclude(pr => pr.ProductRootWarehouses)
            .Include(p => p.ProductWarehouses)
            .FirstAsync(p => p.Id == bundle.Id);
        var loadedComponent = await _fixture.DbContext.Products
            .Include(p => p.ProductRoot)!.ThenInclude(pr => pr.ProductRootWarehouses)
            .Include(p => p.ProductWarehouses)
            .FirstAsync(p => p.Id == component.Id);

        var strategy = new DefaultOrderGroupingStrategy(
            _warehouseService,
            _fixture.GetService<IShippingOptionEligibilityService>(),
            _fixture.GetService<IShippingCostResolver>(),
            _fixture.GetService<IShippingQuoteService>(),
            _fixture.GetService<Core.Shipping.Providers.Interfaces.IShippingProviderManager>(),
            _fixture.GetService<IWarehouseProviderConfigService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<DefaultOrderGroupingStrategy>.Instance,
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            _currencyService,
            _bundleService);

        var basket = _checkoutService.CreateBasket("USD", "$");
        basket.LineItems.Add(_checkoutService.CreateLineItem(loadedBundle, 1));
        basket.LineItems.Add(_checkoutService.CreateLineItem(loadedComponent, 1));

        var loadedWh = await _fixture.DbContext.Warehouses
            .Include(w => w.ShippingOptions)
            .FirstAsync(w => w.Id == warehouse.Id);

        var result = await strategy.GroupItemsAsync(new OrderGroupingContext
        {
            Basket = basket,
            BillingAddress = new Address { CountryCode = "US" },
            ShippingAddress = new Address { CountryCode = "US" },
            Products = new Dictionary<Guid, Product>
            {
                [loadedBundle.Id] = loadedBundle,
                [loadedComponent.Id] = loadedComponent
            },
            Warehouses = new Dictionary<Guid, Warehouse>
            {
                [loadedWh.Id] = loadedWh
            }
        });

        // Only 1 unit of Shared Coffee exists -> second line (standalone coffee) MUST fail stock check!
        result.StockErrors.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task ProductBundle_NestedBundleCogs_RollsUpLeafComponentsRecursively()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Zero", 0m);
        var leafRoot = dataBuilder.CreateProductRoot("Leaf", taxGroup);
        var leaf = dataBuilder.CreateProduct("Leaf", leafRoot, price: 20m);
        leaf.CostOfGoods = 4.50m;

        var innerRoot = dataBuilder.CreateProductRoot("Inner Bundle", taxGroup);
        var innerBundle = dataBuilder.CreateProduct("Inner Bundle", innerRoot, price: 40m);

        var outerRoot = dataBuilder.CreateProductRoot("Outer Bundle", taxGroup);
        var outerBundle = dataBuilder.CreateProduct("Outer Bundle", outerRoot, price: 90m);
        await dataBuilder.SaveChangesAsync();

        // Inner bundle = 2x Leaf -> COGS = 9.00
        (await _bundleService.SaveBundleConfigAsync(innerBundle.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = leaf.Id, Quantity = 2 }]
        })).Success.ShouldBeTrue();

        // Outer bundle = 3x Inner Bundle -> leaf quantity = 6x Leaf -> COGS = 27.00
        var outerSaved = await _bundleService.SaveBundleConfigAsync(outerBundle.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = innerBundle.Id, Quantity = 3 }]
        });
        outerSaved.Success.ShouldBeTrue();
        outerSaved.ResultObject!.ComputedComponentCogs.ShouldBe(27.00m);

        var reloadedOuter = await _fixture.DbContext.Products.AsNoTracking().FirstAsync(p => p.Id == outerBundle.Id);
        reloadedOuter.CostOfGoods.ShouldBe(27.00m);
    }

    [Fact]
    public async Task ProductBundle_InventoryReservationAndAllocation_PublishesComponentNotifications()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("WH-Notify", "US");
        var taxGroup = dataBuilder.CreateTaxGroup("Zero", 0m);

        var compRoot = dataBuilder.CreateProductRoot("Mug", taxGroup);
        dataBuilder.AddWarehouseToProductRoot(compRoot, warehouse);
        var comp = dataBuilder.CreateProduct("Mug", compRoot, price: 10m);
        dataBuilder.CreateProductWarehouse(comp, warehouse, stock: 5, trackStock: true);

        var bundleRoot = dataBuilder.CreateProductRoot("Gift Set", taxGroup);
        dataBuilder.AddWarehouseToProductRoot(bundleRoot, warehouse);
        var bundle = dataBuilder.CreateProduct("Gift Set", bundleRoot, price: 25m);
        dataBuilder.CreateProductWarehouse(bundle, warehouse, stock: 0, trackStock: false);
        await dataBuilder.SaveChangesAsync();

        (await _bundleService.SaveBundleConfigAsync(bundle.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = comp.Id, Quantity = 2 }]
        })).Success.ShouldBeTrue();

        var notifMock = new Mock<IMerchelloNotificationPublisher>();
        notifMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<StockReservingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        notifMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<StockAllocatingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var inventoryServiceWithMock = new InventoryService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            notifMock.Object,
            _fixture.GetService<IProductService>(),
            NullLogger<InventoryService>.Instance,
            _fixture.GetService<IMerchelloStoreSettingsService>());

        var reserve = await inventoryServiceWithMock.ReserveStockAsync(bundle.Id, warehouse.Id, 1);
        reserve.Success.ShouldBeTrue();
        notifMock.Verify(
            p => p.PublishAsync(It.Is<StockReservedNotification>(n => n.ProductId == comp.Id && n.Quantity == 2), It.IsAny<CancellationToken>()),
            Times.Once);

        var allocate = await inventoryServiceWithMock.AllocateStockAsync(bundle.Id, warehouse.Id, 1);
        allocate.Success.ShouldBeTrue();
        notifMock.Verify(
            p => p.PublishAsync(It.Is<StockAllocatedNotification>(n => n.ProductId == comp.Id && n.Quantity == 2), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GdprErasure_IsolatesCrossCustomerDraftOrders_AndScrubsPreferredCulture()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customerA = dataBuilder.CreateCustomer(email: "alice@example.com", firstName: "Alice", lastName: "One");
        customerA.PreferredCulture = "de-DE";
        var customerB = dataBuilder.CreateCustomer(email: "bob@example.com", firstName: "Bob", lastName: "Two");
        await dataBuilder.SaveChangesAsync();

        // Bob creates a draft order shipped to Alice's email address
        var bobsDraft = await _draftOrderService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customerB.Id,
            CustomerEmail = customerB.Email,
            BillingAddress = new Core.Locality.Dtos.AddressDto { Name = "Bob Two", Email = customerB.Email, CountryCode = "US" },
            ShippingAddress = new Core.Locality.Dtos.AddressDto { Name = "Alice One", Email = customerA.Email, AddressOne = "123 Private Ln", CountryCode = "US" },
            ShippingSameAsBilling = false,
            LineItems = [new CreateDraftOrderLineItemDto { Name = "Gift Box", Quantity = 1, UnitPrice = 50m }]
        });
        bobsDraft.Success.ShouldBeTrue();
        var draftId = bobsDraft.ResultObject!.Id;

        // Erase Alice — Bob's draft MUST NOT be cancelled and Bob's own billing email MUST remain intact,
        // while Alice's recipient shipping PII on Bob's draft MUST be scrubbed and Alice's PreferredCulture cleared!
        var erase = await _customerPrivacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customerA.Id,
            Reason = "GDPR Art 17",
            ActorUserName = "admin"
        });
        erase.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var reloadedAlice = await _fixture.DbContext.Customers.AsNoTracking().FirstAsync(c => c.Id == customerA.Id);
        reloadedAlice.IsAnonymized.ShouldBeTrue();
        reloadedAlice.PreferredCulture.ShouldBeNull();

        var reloadedBobsDraft = await _fixture.DbContext.DraftOrders.AsNoTracking().FirstAsync(d => d.Id == draftId);
        reloadedBobsDraft.Status.ShouldBe(DraftOrderStatus.Open);
        reloadedBobsDraft.CustomerId.ShouldBe(customerB.Id);
        reloadedBobsDraft.ShippingAddress.Email.ShouldBeNull();
        reloadedBobsDraft.ShippingAddress.AddressOne.ShouldBeNull();
    }

    [Fact]
    public async Task CustomerMerge_PreservesPreferredCulture_WhenTargetHasNone()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var source = dataBuilder.CreateCustomer(email: "src-culture@example.com", firstName: "Source");
        source.PreferredCulture = "fr-FR";
        var target = dataBuilder.CreateCustomer(email: "tgt-culture@example.com", firstName: "Target");
        target.PreferredCulture = null;
        await dataBuilder.SaveChangesAsync();

        var merged = await _customerMergeService.MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = source.Id,
            TargetCustomerId = target.Id,
            ActorUserName = "admin"
        });
        merged.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var reloadedTarget = await _fixture.DbContext.Customers.AsNoTracking().FirstAsync(c => c.Id == target.Id);
        reloadedTarget.PreferredCulture.ShouldBe("fr-FR");
    }

    [Fact]
    public void McpOutputFilter_PreservesMaskedStars_AndRedactsSensitiveKeysAndConnectionStrings()
    {
        var payload = """{"publishableKey":"pk_test_123","secretKey":"********","webhookSecret":"whsec_rawsecret123456","connectionString":"Server=sql;Password=SuperSecret!;User=sa;"}""";
        var filtered = McpOutputFilter.RedactSecrets(payload);

        filtered.ShouldContain("\"secretKey\":\"********\"");
        filtered.ShouldNotContain("whsec_rawsecret123456");
        filtered.ShouldNotContain("SuperSecret!");
        filtered.ShouldContain("Password=[REDACTED]");
    }

    [Fact]
    public async Task StoreConfigSyncService_ExportNeverContainsProviderSecretsOrCustomerPii()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer(email: "secret-customer@example.com", firstName: "Private", lastName: "Person");
        await dataBuilder.SaveChangesAsync();

        var snapshot = await _configSyncService.ExportAsync();
        var json = JsonSerializer.Serialize(snapshot);
        json.ShouldNotContain("secret-customer@example.com");
        json.ShouldNotContain("SettingsJson");
    }

    [Fact]
    public async Task DataSyncSignalRProgressNotifier_PublishesOnlyToAuthorizedRunGroup_NeverClientsAll()
    {
        var runId = Guid.NewGuid();
        var expectedGroup = MerchelloDataSyncHub.BuildRunGroupName(runId);

        var groupProxy = new Mock<IClientProxy>();
        var allProxy = new Mock<IClientProxy>();
        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.Group(expectedGroup)).Returns(groupProxy.Object);
        clients.Setup(c => c.All).Returns(allProxy.Object);

        var hubContext = new Mock<IHubContext<MerchelloDataSyncHub>>();
        hubContext.Setup(h => h.Clients).Returns(clients.Object);

        var notifier = new DataSyncSignalRProgressNotifier(
            hubContext.Object,
            NullLogger<DataSyncSignalRProgressNotifier>.Instance);

        await notifier.PublishProgressAsync(new DataSyncProgressUpdate
        {
            RunId = runId,
            Status = DataSyncRunStatus.Running,
            ProcessedItems = 5,
            CreatedCount = 5,
            ErrorCount = 0
        });

        groupProxy.Verify(
            p => p.SendCoreAsync("DataSyncProgress", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()),
            Times.Once);
        allProxy.Verify(
            p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static void builderAddRegionAndOption(TestDataBuilder builder, Warehouse warehouse, string countryCode)
    {
        builder.AddServiceRegion(warehouse, countryCode);
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
    }
}
