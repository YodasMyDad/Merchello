using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Markets.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Handlers;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Subscriptions.Services;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// Wave 1B adversarial regression tests covering Shared Core Engine fixes across:
/// InvoiceService, InvoiceEditService, CheckoutService, SubscriptionService, and SubscriptionCheckoutHandler.
/// </summary>
[Collection("Integration Tests")]
public class AdversarialAuditCoreEngineTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AdversarialAuditCoreEngineTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    #region 1. Agent 8 P0-1: CreateOrderFromBasket runs FX & External Tax OUTSIDE SQLite Write Lock

    [Fact]
    public async Task CreateOrderFromBasket_FxAndExternalTaxCalls_ExecuteOutsideSqliteWriteTransaction()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("US WH", "US");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);
        var shippingOption = data.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        shippingOption.ProviderKey = "flat-rate";
        var taxGroup = data.CreateTaxGroup("Standard Tax", 10m);
        var root = data.CreateProductRoot("Precision Kettle", taxGroup);
        var product = data.CreateProduct("Precision Kettle - Steel", root, price: 100m);
        data.AddWarehouseToProductRoot(root, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 25, trackStock: true);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var fxConcurrentWriteSucceeded = false;
        var fxCacheMock = new Mock<IExchangeRateCache>();
        fxCacheMock
            .Setup(c => c.GetRateQuoteAsync("EUR", "USD", It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                // If CreateOrderFromBasket held a SQLite write lock here, a concurrent ExecuteWriteWithContextAsync
                // on a separate scope would contend/deadlock. Succeeding proves zero write transaction is open.
                using var probeScope = scopeProvider.CreateScope();
                await probeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    await db.TaxGroups.AsNoTracking().CountAsync();
                    return true;
                });
                probeScope.Complete();
                fxConcurrentWriteSucceeded = true;

                return new ExchangeRateQuote(1.25m, DateTime.UtcNow, "test-fx");
            });
        fxCacheMock
            .Setup(c => c.GetRateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1.25m);

        var taxConcurrentWriteSucceeded = false;
        var taxOrchMock = new Mock<ITaxOrchestrationService>();
        taxOrchMock
            .Setup(t => t.CalculateAsync(It.IsAny<TaxOrchestrationRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (TaxOrchestrationRequest req, CancellationToken ct) =>
            {
                // Prove external HTTP tax orchestration executes outside ExecuteWriteWithContextAsync
                using var probeScope = scopeProvider.CreateScope();
                await probeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    await db.TaxGroups.AsNoTracking().CountAsync(ct);
                    return true;
                });
                probeScope.Complete();
                taxConcurrentWriteSucceeded = true;

                return TaxOrchestrationResult.Provider(
                    "external-test",
                    new TaxCalculationResult
                    {
                        Success = true,
                        TotalTax = 8m,
                        ShippingTax = 0m,
                        TransactionId = $"ext-{req.ReferenceNumber}",
                        LineResults = req.LineItems
                            .Select(li => new LineTaxResult
                            {
                                Sku = li.Sku,
                                TaxRate = 10m,
                                TaxAmount = 8m,
                                IsTaxable = true
                            })
                            .ToList()
                    });
            });

        var invoiceService = new InvoiceService(
            scopeProvider,
            _fixture.GetService<IShippingService>(),
            _fixture.GetService<IShippingCostResolver>(),
            _fixture.GetService<IShippingProviderManager>(),
            _fixture.GetService<IInventoryService>(),
            _fixture.GetService<IOrderStatusHandler>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICustomerService>(),
            new Lazy<ICheckoutDiscountService>(() => _fixture.GetService<ICheckoutDiscountService>()),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            fxCacheMock.Object,
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<ILineItemService>(),
            _fixture.GetService<IDiscountService>(),
            _fixture.GetService<ITaxProviderManager>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<OrderFactory>(),
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<AddressFactory>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", DefaultShippingCountry = "US" }),
            NullLogger<InvoiceService>.Instance,
            taxOrchestrationService: taxOrchMock.Object,
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            discountEngine: _fixture.GetService<IDiscountEngine>(),
            taxService: _fixture.GetService<ITaxService>(),
            storeContext: _fixture.GetService<IStoreContext>(),
            sellingPlanService: _fixture.GetService<ISellingPlanService>());

        var checkoutService = _fixture.GetService<ICheckoutService>();
        var basket = data.CreateBasket(currencyCode: "EUR", currencySymbol: "€");
        var line = data.CreateBasketLineItem(product, quantity: 1);
        basket.LineItems.Add(line);
        var billingAddress = new Address
        {
            Name = "Ada Lovelace",
            AddressOne = "100 Main St",
            TownCity = "Austin",
            CountyState = new CountyState { Name = "Texas", RegionCode = "TX" },
            PostalCode = "78701",
            Country = "United States",
            CountryCode = "US",
            Email = "lockfree@example.com"
        };
        var shippingAddress = new Address
        {
            Name = "Ada Lovelace",
            AddressOne = "100 Main St",
            TownCity = "Austin",
            CountyState = new CountyState { Name = "Texas", RegionCode = "TX" },
            PostalCode = "78701",
            Country = "United States",
            CountryCode = "US",
            Email = "lockfree@example.com"
        };
        basket.BillingAddress = billingAddress;
        basket.ShippingAddress = shippingAddress;
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = billingAddress,
            ShippingAddress = shippingAddress
        };

        var createResult = await invoiceService.CreateOrderFromBasketAsync(basket, session);

        createResult.Success.ShouldBeTrue(string.Join("; ", createResult.Messages.Select(m => m.Message)));
        fxConcurrentWriteSucceeded.ShouldBeTrue();
        taxConcurrentWriteSucceeded.ShouldBeTrue();
        createResult.ResultObject!.Tax.ShouldBe(8m);
        createResult.ResultObject.PricingExchangeRate.ShouldBe(1.25m);
    }

    #endregion

    #region 2. Agent 5 P1-1: Stale Selling Plan Re-Validation (InvoiceService & CheckoutService)

    [Fact]
    public async Task StaleSellingPlan_DeactivatedPlan_FailsCreateOrderAndStripsOnBasketRefresh()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("US WH", "US");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);
        var shipOpt = data.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        shipOpt.ProviderKey = "flat-rate";
        var taxGroup = data.CreateTaxGroup("Zero Tax", 0m);
        var root = data.CreateProductRoot("Coffee Beans", taxGroup);
        var product = data.CreateProduct("Coffee Beans - 1kg", root, price: 40m);
        data.AddWarehouseToProductRoot(root, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var sellingPlanService = _fixture.GetService<ISellingPlanService>();
        var groupRes = await sellingPlanService.CreateGroupAsync(new CreateSellingPlanGroupDto
        {
            Name = "Subscribe & Save",
            AllowOneTimePurchase = true,
            IsActive = true,
            SellingPlans =
            [
                new CreateSellingPlanDto
                {
                    Name = "Monthly 20% Off",
                    BillingInterval = BillingInterval.Monthly,
                    BillingIntervalCount = 1,
                    PricingAdjustmentType = SellingPlanDiscountType.Percentage,
                    PricingAdjustmentValue = 20m,
                    TrialDays = 7,
                    IsActive = true
                }
            ]
        });
        groupRes.Success.ShouldBeTrue();
        var group = groupRes.ResultObject!;
        var plan = group.SellingPlans.Single();
        await sellingPlanService.SetProductSellingPlanGroupsAsync(root.Id, [group.Id]);

        var checkoutService = _fixture.GetService<ICheckoutService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();

        // 1. Add product with active selling plan (20% off -> $32)
        var basket = data.CreateBasket(currencyCode: "USD", currencySymbol: "$");
        var address = new Address
        {
            Name = "Grace Hopper",
            AddressOne = "1 Ocean Ave",
            TownCity = "Miami",
            PostalCode = "33101",
            CountryCode = "US",
            Email = "stale-plan@example.com"
        };
        basket.BillingAddress = address;
        basket.ShippingAddress = address;
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var resolvedSp = await sellingPlanService.ResolveSellingPlanForProductAsync(root.Id, plan.Id);
        resolvedSp.IsValid.ShouldBeTrue();
        var lineItem = checkoutService.CreateLineItem(product, 1);
        lineItem.ApplyResolvedSellingPlanMetadata(resolvedSp);
        await checkoutService.AddToBasketAsync(basket, lineItem, "US");
        basket.LineItems.Single().Amount.ShouldBe(32m);
        basket.LineItems.Single().IsSubscriptionLine().ShouldBeTrue();

        // 2. Edit selling plan discount from 20% -> 10% and verify RefreshRecoveredBasketAsync applies new terms ($36)
        await using (var db = _fixture.CreateDbContext())
        {
            var trackedPlan = await db.SellingPlans.FirstAsync(p => p.Id == plan.Id);
            trackedPlan.PricingAdjustmentValue = 10m;
            await db.SaveChangesAsync();
        }

        var editWarnings = await checkoutService.RefreshRecoveredBasketAsync(basket);
        basket.LineItems.Single().Amount.ShouldBe(36m);
        basket.LineItems.Single().GetSellingPlanDiscount().DiscountValue.ShouldBe(10m);

        // 3. Deactivate selling plan -> CreateOrderFromBasketAsync MUST fail closed (never invoice stale terms)
        await using (var db = _fixture.CreateDbContext())
        {
            var trackedPlan = await db.SellingPlans.FirstAsync(p => p.Id == plan.Id);
            trackedPlan.IsActive = false;
            await db.SaveChangesAsync();
        }

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = address,
            ShippingAddress = address
        };
        var failedOrder = await invoiceService.CreateOrderFromBasketAsync(basket, session);
        failedOrder.Success.ShouldBeFalse();

        // 4. RefreshRecoveredBasketAsync MUST strip all subscription/selling plan keys and restore full price ($40)
        var deactivateWarnings = await checkoutService.RefreshRecoveredBasketAsync(basket);
        deactivateWarnings.ShouldNotBeEmpty();
        var refreshedLine = basket.LineItems.Single();
        refreshedLine.IsSubscriptionLine().ShouldBeFalse();
        refreshedLine.GetSellingPlanId().ShouldBeNull();
        refreshedLine.Amount.ShouldBe(40m);
    }

    #endregion

    #region 3. Agent 5 P1-2: FixedAmount Selling Plan Tax-Basis Scaling in CheckoutService

    [Fact]
    public async Task CheckoutService_FixedAmountSellingPlan_NetStoreToGrossMarket_ScalesByDestinationTaxRate()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("EU WH", "DE");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "DE", IsExcluded = false }]);
        data.CreateShippingOption("EU Standard", warehouse, fixedCost: 5m);

        var vatGroup = data.CreateTaxGroup("DE VAT 20%", 20m);
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate
        {
            TaxGroupId = vatGroup.Id,
            CountryCode = "DE",
            TaxPercentage = 20m
        });

        var market = new Market
        {
            Id = Guid.NewGuid(),
            Name = "Germany Gross",
            Alias = "de-gross",
            CurrencyCode = "EUR",
            PricesIncludeTax = true,
            IsActive = true
        };
        market.Countries.Add(new MarketCountry { MarketId = market.Id, CountryCode = "DE" });
        _fixture.DbContext.Markets.Add(market);

        var priceList = new PriceList
        {
            Id = Guid.NewGuid(),
            Name = "DE EUR Price List",
            Alias = "de-eur-list",
            CurrencyCode = "EUR",
            PricesIncludeTax = true,
            IsActive = true
        };
        priceList.Assignments.Add(new PriceListAssignment
        {
            PriceListId = priceList.Id,
            AssignmentType = PriceListAssignmentType.Market,
            MarketId = market.Id
        });
        _fixture.DbContext.PriceLists.Add(priceList);

        var root = data.CreateProductRoot("Matcha Tin", vatGroup);
        var product = data.CreateProduct("Matcha Tin - 100g", root, price: 100m); // $100 net in USD store
        data.AddWarehouseToProductRoot(root, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 20, trackStock: true);

        _fixture.DbContext.PriceListEntries.Add(new PriceListEntry
        {
            Id = Guid.NewGuid(),
            PriceListId = priceList.Id,
            ProductId = product.Id,
            CurrencyCode = "EUR",
            MinQuantity = 1,
            Price = 120m, // €120 gross (includes 20% DE VAT)
            PricesIncludeTax = true
        });

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Set 1:1 USD <-> EUR rate so tax-basis scaling is isolated clearly:
        // $10 FixedAmount discount on net store -> $10 * 1.20 = €12 gross off €120 -> €108 gross!
        _fixture.SetExchangeRate("EUR", "USD", 1m);
        _fixture.SetExchangeRate("USD", "EUR", 1m);

        var sellingPlanService = _fixture.GetService<ISellingPlanService>();
        var group = (await sellingPlanService.CreateGroupAsync(new CreateSellingPlanGroupDto
        {
            Name = "Fixed $10 Off Sub",
            AllowOneTimePurchase = true,
            IsActive = true,
            SellingPlans =
            [
                new CreateSellingPlanDto
                {
                    Name = "Monthly $10 Off",
                    BillingInterval = BillingInterval.Monthly,
                    BillingIntervalCount = 1,
                    PricingAdjustmentType = SellingPlanDiscountType.FixedAmount,
                    PricingAdjustmentValue = 10m,
                    IsActive = true
                }
            ]
        })).ResultObject!;
        var plan = group.SellingPlans.Single();
        await sellingPlanService.SetProductSellingPlanGroupsAsync(root.Id, [group.Id]);

        var checkoutService = _fixture.GetService<ICheckoutService>();
        var basket = data.CreateBasket(currencyCode: "EUR", currencySymbol: "€");
        basket.ShippingAddress = new Address { CountryCode = "DE" };
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var resolvedSp = await sellingPlanService.ResolveSellingPlanForProductAsync(root.Id, plan.Id);
        resolvedSp.IsValid.ShouldBeTrue();
        var lineItem = checkoutService.CreateLineItem(product, 1);
        lineItem.ApplyResolvedSellingPlanMetadata(resolvedSp);
        await checkoutService.AddToBasketAsync(basket, lineItem, "DE");

        var added = basket.LineItems.Single();
        // Net store $10 off scaled by 1.20 DE VAT = €12 off €120 gross -> €108 gross
        added.PresentmentUnitPriceOverride.ShouldBe(108m);
        added.GetSubscriptionRecurringPresentmentUnitAmount().ShouldBe(108m);
    }

    #endregion

    #region 4. Agent 5 P1-5, P1-12 & P2-2: Invoice DiscountContext (MarketId/ShippingOptions) & Guest Shipping Email FirstOrderOnly

    [Fact]
    public async Task InvoiceAndEditDiscountContext_EnforcesMarketIdAndPerOrderShippingOptions()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("US WH", "US");
        var eligibleOption = data.CreateShippingOption("Standard", warehouse, fixedCost: 10m);
        var ineligibleOption = data.CreateShippingOption("Express", warehouse, fixedCost: 25m);
        var taxGroup = data.CreateTaxGroup("Zero Tax", 0m);
        var root = data.CreateProductRoot("Desk Lamp", taxGroup);
        var product = data.CreateProduct("Desk Lamp", root, price: 100m);
        data.AddWarehouseToProductRoot(root, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 20, trackStock: true);

        var marketAId = Guid.NewGuid();
        var marketBId = Guid.NewGuid();

        var customer = data.CreateCustomer("market-disc@example.com", "Alan", "Turing");
        var invoice = data.CreateInvoice(customer.Email, total: 135m, customer: customer);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        invoice.MarketId = marketAId;
        invoice.SubTotal = 100m;
        invoice.AdjustedSubTotal = 100m;
        invoice.Tax = 0m;
        invoice.Total = 135m;
        invoice.ShippingAddress = new Address { CountryCode = "US", AddressOne = "1 Way", TownCity = "NYC", PostalCode = "10001" };

        var order1 = data.CreateOrder(invoice, warehouse, eligibleOption, OrderStatus.ReadyToFulfill);
        order1.ShippingCost = 10m;
        order1.ShippingCostInStoreCurrency = 10m;
        data.CreateLineItem(order1, product, quantity: 1, amount: 100m, isTaxable: false, taxRate: 0m);

        var order2 = data.CreateOrder(invoice, warehouse, ineligibleOption, OrderStatus.ReadyToFulfill);
        order2.ShippingCost = 25m;
        order2.ShippingCostInStoreCurrency = 25m;
        data.CreateLineItem(order2, product, quantity: 1, amount: 0m, isTaxable: false, taxRate: 0m);

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var discountService = _fixture.GetService<IDiscountService>();
        // 1. Market-B-only discount must be rejected on Market-A invoice via both InvoiceService & InvoiceEditService
        var marketBDisc = (await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Market B Exclusive",
            Code = "MKT-B-ONLY",
            Method = DiscountMethod.Code,
            Category = DiscountCategory.AmountOffOrder,
            ValueType = DiscountValueType.FixedAmount,
            Value = 15m,
            AllowedMarketIds = [marketBId],
            StartsAt = DateTime.UtcNow.AddDays(-1)
        })).ResultObject!;

        // 2. Market-A FreeShipping discount restricted to eligibleOption ($10) must discount ONLY $10 (not $35)
        var freeShipDisc = (await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Free Standard Shipping Market A",
            Code = "FREE-STD-A",
            Method = DiscountMethod.Code,
            Category = DiscountCategory.FreeShipping,
            ValueType = DiscountValueType.Free,
            Value = 100m,
            AllowedMarketIds = [marketAId],
            FreeShippingConfig = new CreateFreeShippingParameters
            {
                CountryScope = FreeShippingCountryScope.AllCountries,
                AllowedShippingOptionIds = [eligibleOption.Id]
            },
            StartsAt = DateTime.UtcNow.AddDays(-1)
        })).ResultObject!;

        var invoiceService = _fixture.GetService<IInvoiceService>();
        var invoiceEditService = _fixture.GetService<IInvoiceEditService>();

        // InvoiceService rejects Market-B discount on Market-A invoice
        var wrongMarketApply = await invoiceService.ApplyPromotionalDiscountAsync(new ApplyPromotionalDiscountParameters
        {
            InvoiceId = invoice.Id,
            DiscountId = marketBDisc.Id
        });
        wrongMarketApply.Success.ShouldBeFalse();

        // InvoiceEditService preview also rejects Market-B discount and applies ONLY $10 for Free Standard Shipping
        var previewWrong = await invoiceEditService.PreviewInvoiceEditAsync(invoice.Id, new EditInvoiceDto
        {
            OrderDiscountCodes = ["MKT-B-ONLY"]
        });
        previewWrong.ShouldNotBeNull();
        previewWrong!.DiscountTotal.ShouldBe(0m);
        previewWrong.Warnings.ShouldNotBeEmpty();

        var previewFreeShip = await invoiceEditService.PreviewInvoiceEditAsync(invoice.Id, new EditInvoiceDto
        {
            OrderDiscountCodes = ["FREE-STD-A"]
        });
        previewFreeShip.ShouldNotBeNull();
        previewFreeShip!.DiscountTotal.ShouldBe(10m); // Only eligibleOption ($10), NOT ineligibleOption ($25)

        // InvoiceService.ApplyPromotionalDiscountAsync applies ONLY $10 for Free Standard Shipping on Market-A
        var rightMarketApply = await invoiceService.ApplyPromotionalDiscountAsync(new ApplyPromotionalDiscountParameters
        {
            InvoiceId = invoice.Id,
            DiscountId = freeShipDisc.Id
        });
        rightMarketApply.Success.ShouldBeTrue(string.Join("; ", rightMarketApply.Messages.Select(m => m.Message)));
        rightMarketApply.ResultObject!.Discount.ShouldBe(10m);
    }

    [Fact]
    public async Task CreateOrderFromBasket_FirstOrderOnly_BlocksRepeatGuestReusingShippingEmail()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("US WH", "US");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);
        var shipOpt = data.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        shipOpt.ProviderKey = "flat-rate";
        var taxGroup = data.CreateTaxGroup("Zero Tax", 0m);
        var root = data.CreateProductRoot("Ceramic Mug", taxGroup);
        var product = data.CreateProduct("Ceramic Mug", root, price: 50m);
        data.AddWarehouseToProductRoot(root, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);

        // Prior paid order under a different billing email, but same shipping email
        var priorCustomer = data.CreateCustomer("guest-first@example.com", "Pat", "Lee");
        var priorInvoice = data.CreateInvoice("guest-first@example.com", total: 55m, customer: priorCustomer);
        priorInvoice.ShippingAddress = new Address
        {
            Name = "Pat Lee",
            AddressOne = "10 Elm St",
            TownCity = "Austin",
            PostalCode = "78701",
            CountryCode = "US",
            Email = "shared-shipping@example.com"
        };
        var priorPayment = data.CreatePayment(priorInvoice, amount: 55m, currencyCode: "USD");
        priorPayment.PaymentSuccess = true;
        priorPayment.PaymentType = PaymentType.Payment;

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var discountService = _fixture.GetService<IDiscountService>();
        var firstOrderDisc = (await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Welcome 10 Off",
            Code = "WELCOME10",
            Method = DiscountMethod.Code,
            Category = DiscountCategory.AmountOffOrder,
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            FirstOrderOnly = true,
            StartsAt = DateTime.UtcNow.AddDays(-1)
        })).ResultObject!;

        var checkoutService = _fixture.GetService<ICheckoutService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();

        var basket = data.CreateBasket(currencyCode: "USD", currencySymbol: "$");
        var billing = new Address
        {
            Name = "Pat Lee",
            AddressOne = "10 Elm St",
            TownCity = "Austin",
            PostalCode = "78701",
            CountryCode = "US",
            Email = "brand-new-billing@example.com"
        };
        var shipping = new Address
        {
            Name = "Pat Lee",
            AddressOne = "10 Elm St",
            TownCity = "Austin",
            PostalCode = "78701",
            CountryCode = "US",
            Email = "shared-shipping@example.com"
        };
        basket.BillingAddress = billing;
        basket.ShippingAddress = shipping;
        basket.LineItems.Add(data.CreateBasketLineItem(product, quantity: 1));
        var discountLine = _fixture.GetService<LineItemFactory>().CreateDiscountLineItem(
            name: firstOrderDisc.Name,
            sku: $"PROMO-{firstOrderDisc.Id}",
            amount: -10m,
            extendedData: new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.DiscountId] = firstOrderDisc.Id.ToString(),
                [Constants.ExtendedDataKeys.DiscountCode] = "WELCOME10"
            });
        basket.LineItems.Add(discountLine);
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = billing,
            ShippingAddress = shipping
        };

        var createResult = await invoiceService.CreateOrderFromBasketAsync(basket, session);
        createResult.Success.ShouldBeFalse();
    }

    #endregion

    #region 5. Agent 7 P1-3: Local Pickup Validation Bypass (Digital-Only & Non-Pickup Warehouse)

    [Fact]
    public async Task LocalPickup_DigitalOnlyBasketAndNonPickupWarehouse_RejectedWithoutMutatingSessionOrAddress()
    {
        var data = _fixture.CreateDataBuilder();
        var nonPickupWh = data.CreateWarehouse("Parcel Only Warehouse", "US");
        nonPickupWh.AllowLocalPickup = false;
        nonPickupWh.Address = new Address
        {
            AddressOne = "999 Warehouse Blvd",
            TownCity = "Newark",
            PostalCode = "07101",
            CountryCode = "US"
        };
        nonPickupWh.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);
        data.CreateShippingOption("Parcel", nonPickupWh, fixedCost: 10m);

        var pickupWh = data.CreateWarehouse("Flagship Pickup Store", "US");
        pickupWh.AllowLocalPickup = true;
        pickupWh.Address = new Address
        {
            AddressOne = "500 Fifth Ave",
            TownCity = "New York",
            PostalCode = "10110",
            CountryCode = "US"
        };
        pickupWh.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);

        var physicalRoot = data.CreateProductRoot("Physical Book");
        var physicalProd = data.CreateProduct("Physical Book", physicalRoot, price: 25m);
        data.AddWarehouseToProductRoot(physicalRoot, nonPickupWh);
        data.CreateProductWarehouse(physicalProd, nonPickupWh, stock: 10, trackStock: true);

        var digitalRoot = data.CreateProductRoot("Digital Ebook");
        digitalRoot.IsDigitalProduct = true;
        var digitalProd = data.CreateProduct("Digital Ebook", digitalRoot, price: 15m);

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var checkoutService = _fixture.GetService<ICheckoutService>();
        var shopperAddress = new Address
        {
            Name = "Shopper",
            AddressOne = "123 Home Ln",
            TownCity = "Chicago",
            PostalCode = "60601",
            CountryCode = "US",
            Email = "pickup-guard@example.com"
        };

        // 1. Physical basket submitting pickup:{nonPickupWh} -> rejected & ShippingAddress untouched
        var physBasket = data.CreateBasket(currencyCode: "USD", currencySymbol: "$");
        physBasket.BillingAddress = shopperAddress;
        physBasket.ShippingAddress = shopperAddress;
        physBasket.LineItems.Add(data.CreateBasketLineItem(physicalProd, 1));
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = physBasket });

        var physSession = new CheckoutSession
        {
            BasketId = physBasket.Id,
            BillingAddress = shopperAddress,
            ShippingAddress = shopperAddress,
            FulfillmentMode = "ship"
        };

        var nonPickupSave = await checkoutService.SaveShippingSelectionsAsync(new SaveShippingSelectionsParameters
        {
            Basket = physBasket,
            Session = physSession,
            Selections = new Dictionary<Guid, string>
            {
                [Guid.NewGuid()] = SelectionKeyExtensions.ForLocalPickup(nonPickupWh.Id)
            }
        });
        nonPickupSave.Success.ShouldBeFalse();
        physBasket.ShippingAddress.TownCity.ShouldBe("Chicago");
        physBasket.GetProtectedExtendedData().ContainsKey(Constants.ExtendedDataKeys.PickupOriginWarehouseId).ShouldBeFalse();

        // 2. Digital-only basket submitting pickup:{pickupWh} via SaveShippingSelectionsAsync -> rejected
        var digBasket = data.CreateBasket(currencyCode: "USD", currencySymbol: "$");
        digBasket.BillingAddress = shopperAddress;
        digBasket.ShippingAddress = shopperAddress;
        var digLine = data.CreateBasketLineItem(digitalProd, 1);
        digLine.ExtendedData["IsDigital"] = true;
        digBasket.LineItems.Add(digLine);
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = digBasket });

        var digSession = new CheckoutSession
        {
            BasketId = digBasket.Id,
            BillingAddress = shopperAddress,
            ShippingAddress = shopperAddress,
            FulfillmentMode = "ship"
        };

        var digPickupSave = await checkoutService.SaveShippingSelectionsAsync(new SaveShippingSelectionsParameters
        {
            Basket = digBasket,
            Session = digSession,
            Selections = new Dictionary<Guid, string>
            {
                [Guid.NewGuid()] = SelectionKeyExtensions.ForLocalPickup(pickupWh.Id)
            }
        });
        digPickupSave.Success.ShouldBeFalse();
        digBasket.ShippingAddress.TownCity.ShouldBe("Chicago");
        digBasket.GetProtectedExtendedData().ContainsKey(Constants.ExtendedDataKeys.PickupOriginWarehouseId).ShouldBeFalse();

        // 3. Digital-only basket calling SetFulfillmentModeAsync("pickup") -> rejected early without mutating session
        var digModeSwitch = await checkoutService.SetFulfillmentModeAsync(new SetFulfillmentModeParameters
        {
            Basket = digBasket,
            Session = digSession,
            FulfillmentMode = "pickup",
            PickupWarehouseId = pickupWh.Id
        });
        digModeSwitch.Success.ShouldBeFalse();
        digSession.FulfillmentMode.ShouldBe("ship");
        digSession.SelectedPickupWarehouseId.ShouldBeNull();
    }

    #endregion

    #region 6. Agent 6 P0-1: Renewal Stock Reservation (OnHold vs Backorder AwaitingStock)

    [Fact]
    public async Task SubscriptionRenewal_AllowBackorderFalse_MarksOnHoldAndExcludedFromBackorderPromotion_AllowBackorderTrue_MarksAwaitingStock()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Fulfilment WH", "US");
        var rootNoBo = data.CreateProductRoot("No Backorder Roast");
        rootNoBo.IsSubscriptionProduct = true;
        var prodNoBo = data.CreateProduct("No Backorder Roast", rootNoBo, price: 30m);
        data.AddWarehouseToProductRoot(rootNoBo, warehouse);
        var pwNoBo = data.CreateProductWarehouse(prodNoBo, warehouse, stock: 1, trackStock: true);
        pwNoBo.AllowBackorder = false;

        var rootWithBo = data.CreateProductRoot("Backorder Roast");
        rootWithBo.IsSubscriptionProduct = true;
        var prodWithBo = data.CreateProduct("Backorder Roast", rootWithBo, price: 30m);
        data.AddWarehouseToProductRoot(rootWithBo, warehouse);
        var pwWithBo = data.CreateProductWarehouse(prodWithBo, warehouse, stock: 1, trackStock: true);
        pwWithBo.AllowBackorder = true;

        var customer = data.CreateCustomer("renewal-bo@example.com", "Ada", "Lovelace");
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var fulfilmentMock = new Mock<IFulfilmentSubmissionService>();
        var subService = CreateSubscriptionService(fulfilmentSubmissionService: fulfilmentMock.Object);

        // Case 1: AllowBackorder == false, requesting qty 3 when stock == 1 -> OnHold (NOT AwaitingStock), not promoted
        var subNoBo = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = prodNoBo.Id,
            PaymentProviderAlias = "manual",
            PlanName = "No Backorder Roast",
            UnitAmount = 30m,
            CurrencyCode = "USD",
            Quantity = 3,
            WarehouseId = warehouse.Id
        })).ResultObject!;

        var renewNoBo = await subService.ProcessRenewalWebhookAsync("manual", new SubscriptionWebhookData
        {
            ProviderSubscriptionId = subNoBo.ProviderSubscriptionId,
            ProviderInvoiceId = "inv_nobo_001",
            Amount = 90m,
            CurrencyCode = "USD",
            Quantity = 3
        }, transactionId: "tx_nobo_001");
        renewNoBo.Success.ShouldBeTrue();

        // Case 2: AllowBackorder == true, requesting qty 3 when stock == 1 -> reserved into backorder -> AwaitingStock
        var subWithBo = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = prodWithBo.Id,
            PaymentProviderAlias = "manual",
            PlanName = "Backorder Roast",
            UnitAmount = 30m,
            CurrencyCode = "USD",
            Quantity = 3,
            WarehouseId = warehouse.Id
        })).ResultObject!;

        var renewWithBo = await subService.ProcessRenewalWebhookAsync("manual", new SubscriptionWebhookData
        {
            ProviderSubscriptionId = subWithBo.ProviderSubscriptionId,
            ProviderInvoiceId = "inv_withbo_001",
            Amount = 90m,
            CurrencyCode = "USD",
            Quantity = 3
        }, transactionId: "tx_withbo_001");
        renewWithBo.Success.ShouldBeTrue();

        await using (var db = _fixture.CreateDbContext())
        {
            var orderNoBo = await db.SubscriptionInvoices
                .AsNoTracking()
                .Where(si => si.ProviderInvoiceId == "inv_nobo_001")
                .SelectMany(si => si.Invoice!.Orders!)
                .Include(o => o.LineItems)
                .SingleAsync();
            orderNoBo.Status.ShouldBe(OrderStatus.OnHold);

            var orderWithBo = await db.SubscriptionInvoices
                .AsNoTracking()
                .Where(si => si.ProviderInvoiceId == "inv_withbo_001")
                .SelectMany(si => si.Invoice!.Orders!)
                .Include(o => o.LineItems)
                .SingleAsync();
            orderWithBo.Status.ShouldBe(OrderStatus.AwaitingStock);
            var boLine = orderWithBo.LineItems!.Single(li => li.LineItemType == LineItemType.Product);
            Convert.ToBoolean(boLine.ExtendedData[Constants.ExtendedDataKeys.IsBackorder].UnwrapJsonElement()).ShouldBeTrue();
        }

        // Replenishing stock for prodNoBo must NOT trigger BackorderPromotionService to auto-promote the OnHold renewal
        var promotionService = _fixture.GetService<IBackorderPromotionService>();
        var promoted = await promotionService.PromoteAwaitingStockOrdersAsync(prodNoBo.Id, warehouse.Id);
        promoted.ShouldBe(0);

        fulfilmentMock.Verify(
            f => f.SubmitOrderAsync(It.IsAny<SubmitFulfilmentOrderParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    #endregion

    #region 7. Agent 5 P1-9, P1-10, P2-8 & Agent 7 P3-7: Renewal Shipping Tax/Weight Tiers, Dynamic Address, Cross-Tax Guard & StoreId Normalization

    [Fact]
    public async Task SubscriptionRenewal_WeightTiersShippingTaxAndGatewayTax_ComputesExactTotals()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("UK WH", "GB");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "GB", IsExcluded = false }]);
        var shipOpt = data.CreateShippingOption("Weight Tiered", warehouse, fixedCost: 5m);
        shipOpt.ProviderKey = "flat-rate";
        shipOpt.SetShippingWeightTiers(
        [
            new ShippingWeightTier
            {
                ShippingOptionId = shipOpt.Id,
                CountryCode = "GB",
                MinWeightKg = 2m,
                MaxWeightKg = null,
                Surcharge = 10m // 5 + 10 = 15 when weight >= 2 kg
            }
        ]);

        var vatGroup = data.CreateTaxGroup("UK VAT 20%", 20m);
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = vatGroup.Id, CountryCode = "GB", TaxPercentage = 20m });

        var root = data.CreateProductRoot("Heavy Beans", vatGroup);
        root.IsSubscriptionProduct = true;
        var product = data.CreateProduct("Heavy Beans - 1.5kg", root, price: 50m);
        product.PackageConfigurations = [new ProductPackage { Weight = 1.5m }]; // qty 2 -> 3.0 kg -> $15 shipping!
        data.AddWarehouseToProductRoot(root, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 100, trackStock: true);
        var customer = data.CreateCustomer("ship-tax@example.com", "Grace", "Hopper");
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var taxProviderMgrMock = new Mock<ITaxProviderManager>();
        taxProviderMgrMock
            .Setup(m => m.GetShippingTaxConfigurationAsync("GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));

        var subService = CreateSubscriptionService(
            pricesIncludeTax: false,
            storeCurrencyCode: "GBP",
            defaultShippingCountry: "GB",
            taxProviderManager: taxProviderMgrMock.Object);

        // 1. Tax-included renewal on net store with taxable weight-tiered shipping (qty=2 => 3kg => £15 net ship + £3 ship VAT = £18 gross ship)
        // Product: £50 net * 2 = £100 net + £20 VAT = £120 gross; Total charged by gateway = £138!
        var sub1 = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "manual",
            PlanName = "Heavy Beans",
            UnitAmount = 60m, // £50 + 20% VAT
            CurrencyCode = "GBP",
            Quantity = 2,
            TaxIncludedInRenewalAmount = true,
            WarehouseId = warehouse.Id,
            ShippingOptionId = shipOpt.Id,
            ShippingAddress = new Address { AddressOne = "10 Downing St", TownCity = "London", PostalCode = "SW1A 2AA", CountryCode = "GB" }
        })).ResultObject!;

        var renew1 = await subService.ProcessRenewalWebhookAsync("manual", new SubscriptionWebhookData
        {
            ProviderSubscriptionId = sub1.ProviderSubscriptionId,
            ProviderInvoiceId = "inv_wt_tax_001",
            Amount = 138m,
            CurrencyCode = "GBP",
            Quantity = 2
        }, transactionId: "tx_wt_tax_001");
        renew1.Success.ShouldBeTrue();

        // 2. Legacy net subscription (TaxIncludedInRenewal == false) where gateway collects 20% product tax (£100 + £20 = £120, NO shipping)
        // Must NOT misclassify £20 gateway product tax as shipping!
        var sub2 = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "manual",
            PlanName = "Heavy Beans Legacy",
            UnitAmount = 50m, // net
            CurrencyCode = "GBP",
            Quantity = 2,
            TaxIncludedInRenewalAmount = false,
            WarehouseId = warehouse.Id,
            ShippingOptionId = shipOpt.Id,
            ShippingAddress = new Address { AddressOne = "10 Downing St", TownCity = "London", PostalCode = "SW1A 2AA", CountryCode = "GB" }
        })).ResultObject!;

        var renew2 = await subService.ProcessRenewalWebhookAsync("manual", new SubscriptionWebhookData
        {
            ProviderSubscriptionId = sub2.ProviderSubscriptionId,
            ProviderInvoiceId = "inv_gw_tax_002",
            Amount = 120m, // £100 net + £20 gateway tax, zero shipping
            CurrencyCode = "GBP",
            Quantity = 2
        }, transactionId: "tx_gw_tax_002");
        renew2.Success.ShouldBeTrue();

        await using var db = _fixture.CreateDbContext();
        var inv1 = (await db.SubscriptionInvoices
            .AsNoTracking()
            .Include(si => si.Invoice!)
            .ThenInclude(i => i.Orders)
            .SingleAsync(si => si.ProviderInvoiceId == "inv_wt_tax_001")).Invoice!;
        inv1.SubTotal.ShouldBe(100m);
        inv1.Orders!.Single().ShippingCost.ShouldBe(15m); // weight tier applied!
        inv1.Tax.ShouldBe(23m); // £20 product VAT + £3 shipping VAT (NOT dropped!)
        inv1.Total.ShouldBe(138m);

        var inv2 = (await db.SubscriptionInvoices
            .AsNoTracking()
            .Include(si => si.Invoice!)
            .ThenInclude(i => i.Orders)
            .SingleAsync(si => si.ProviderInvoiceId == "inv_gw_tax_002")).Invoice!;
        inv2.SubTotal.ShouldBe(100m);
        inv2.Orders!.Single().ShippingCost.ShouldBe(0m); // NOT misclassified as £15 shipping!
        inv2.Tax.ShouldBe(20m);
        inv2.Total.ShouldBe(120m);
    }

    [Fact]
    public async Task SubscriptionSelfService_DynamicAddress_CrossTaxJurisdictionGuard_QuantityWeightRecalc_AndNullStoreNormalization()
    {
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStore.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStore.GetDefaultStoreAsync())!;
        var storeB = (await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b-sub",
            StoreCurrencyCode = "USD",
            DefaultShippingCountry = "US"
        })).ResultObject!;

        var data = _fixture.CreateDataBuilder();
        var whUs = data.CreateWarehouse("US Flat WH", "US");
        whUs.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);
        var usFlat = data.CreateShippingOption("US Flat", whUs, fixedCost: 5m);
        usFlat.ProviderKey = "flat-rate";
        usFlat.SetShippingWeightTiers(
        [
            new ShippingWeightTier
            {
                ShippingOptionId = usFlat.Id,
                CountryCode = "US",
                MinWeightKg = 3m,
                MaxWeightKg = null,
                Surcharge = 12m // qty 1 (2kg) => $5, qty 2 (4kg) => $17
            }
        ]);

        var whCa = data.CreateWarehouse("CA Dynamic WH", "CA");
        whCa.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "CA", IsExcluded = false }]);
        var caDynamic = data.CreateShippingOption("UPS Canada", whCa, fixedCost: 0m);
        caDynamic.ProviderKey = "ups";

        var taxGroup = data.CreateTaxGroup("Multi-Region Tax", 10m);
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "US", TaxPercentage = 10m });
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "CA", TaxPercentage = 15m });

        var root = data.CreateProductRoot("Protein Tub", taxGroup);
        root.IsSubscriptionProduct = true;
        var product = data.CreateProduct("Protein Tub - 2kg", root, price: 50m);
        product.PackageConfigurations = [new ProductPackage { Weight = 2m }];
        data.AddWarehouseToProductRoot(root, whUs, priorityOrder: 1);
        data.AddWarehouseToProductRoot(root, whCa, priorityOrder: 2);
        data.CreateProductWarehouse(product, whUs, stock: 50, trackStock: true);
        data.CreateProductWarehouse(product, whCa, stock: 50, trackStock: true);

        var customer = data.CreateCustomer("self-service@example.com", "Sam", "Ray");

        // Legacy null-StoreId card (belongs to Default Store)
        var legacyDefaultCard = new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            StoreId = null,
            ProviderAlias = "stripe",
            ProviderCustomerId = "cus_sam",
            ProviderMethodId = "pm_legacy_default",
            MethodType = SavedPaymentMethodType.Card,
            DisplayLabel = "Visa 4242",
            ExpiryMonth = 12,
            ExpiryYear = DateTime.UtcNow.Year + 3
        };
        _fixture.DbContext.SavedPaymentMethods.Add(legacyDefaultCard);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var providerMock = new Mock<IPaymentProvider>();
        var subProviderMock = providerMock.As<ISubscriptionPaymentProvider>();
        subProviderMock.SetupGet(p => p.SubscriptionCapabilities).Returns(new SubscriptionProviderCapabilities
        {
            SupportsQuantityChange = true,
            SupportsPaymentMethodChange = true
        });
        subProviderMock
            .Setup(p => p.CreateSubscriptionAsync(It.IsAny<CreateProviderSubscriptionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ProviderSubscriptionResult.Succeeded($"sub_stripe_{Guid.NewGuid():N}", providerCustomerId: "cus_sam"));
        subProviderMock
            .Setup(p => p.UpdateSubscriptionPaymentMethodAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProviderSubscriptionResult.Succeeded("sub_ok"));

        var storeContext = _fixture.GetService<IStoreContext>();
        var providerMgrMock = new Mock<IPaymentProviderManager>();
        providerMgrMock
            .Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new RegisteredPaymentProvider(
                providerMock.Object,
                new PaymentProviderSetting
                {
                    ProviderAlias = "stripe",
                    DisplayName = "Stripe",
                    IsEnabled = true,
                    // Store B has a Stripe account of its own
                    StoreId = storeContext.CurrentStoreId == storeB.Id ? storeB.Id : null
                }));

        var subService = CreateSubscriptionService(
            pricesIncludeTax: false,
            storeCurrencyCode: "USD",
            defaultShippingCountry: "US",
            paymentProviderManager: providerMgrMock.Object);

        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            // 1. UpdateQuantityAsync recalculates weight-tiered flat-rate SubscriptionShippingCost ($5 -> $17)
            var manualSub = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
            {
                CustomerId = customer.Id,
                ProductId = product.Id,
                PaymentProviderAlias = "manual",
                PlanName = "Protein Tub",
                UnitAmount = 50m,
                CurrencyCode = "USD",
                Quantity = 1,
                WarehouseId = whUs.Id,
                ShippingOptionId = usFlat.Id,
                InitialShippingCost = 5m,
                ShippingAddress = new Address { AddressOne = "1 Main", TownCity = "Austin", PostalCode = "78701", CountryCode = "US" }
            })).ResultObject!;

            var qtyRes = await subService.UpdateQuantityAsync(manualSub.Id, 2);
            qtyRes.Success.ShouldBeTrue(string.Join("; ", qtyRes.Messages.Select(m => m.Message)));
            Convert.ToDecimal(qtyRes.ResultObject!.ExtendedData[Constants.ExtendedDataKeys.SubscriptionShippingCost].UnwrapJsonElement()).ShouldBe(17m);

            // 2. Dynamic-only servable warehouse on UpdateShippingAddressAsync selects CA warehouse & clears flat-rate metadata
            var dynAddrRes = await subService.UpdateShippingAddressAsync(manualSub.Id, new Address
            {
                AddressOne = "100 King St",
                TownCity = "Toronto",
                PostalCode = "M5X 1A9",
                CountryCode = "CA"
            });
            dynAddrRes.Success.ShouldBeTrue(string.Join("; ", dynAddrRes.Messages.Select(m => m.Message)));
            dynAddrRes.ResultObject!.ExtendedData[Constants.ExtendedDataKeys.SubscriptionWarehouseId].UnwrapJsonElement().ShouldNotBeNull().ToString()
                .ShouldBe(whCa.Id.ToString());
            dynAddrRes.ResultObject.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.SubscriptionShippingOptionId).ShouldBeFalse();
            dynAddrRes.ResultObject.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.SubscriptionShippingCost).ShouldBeFalse();

            // 3. Cross-tax-jurisdiction guard fails closed when TaxIncludedInRenewal == true on non-manual Stripe plan (US 10% -> CA 15%)
            var stripeSub = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
            {
                CustomerId = customer.Id,
                ProductId = product.Id,
                PaymentProviderAlias = "stripe",
                PlanName = "Protein Tub Stripe",
                UnitAmount = 55m, // $50 + 10% US tax
                CurrencyCode = "USD",
                Quantity = 1,
                TaxIncludedInRenewalAmount = true,
                StoreId = defaultStore.Id,
                WarehouseId = whUs.Id,
                ShippingOptionId = usFlat.Id,
                ShippingAddress = new Address { AddressOne = "1 Main", TownCity = "Austin", PostalCode = "78701", CountryCode = "US" }
            })).ResultObject!;

            var crossTaxRes = await subService.UpdateShippingAddressAsync(stripeSub.Id, new Address
            {
                AddressOne = "100 King St",
                TownCity = "Toronto",
                PostalCode = "M5X 1A9",
                CountryCode = "CA"
            });
            crossTaxRes.Success.ShouldBeFalse();

            // 4. Agent 7 P3-7: Null StoreId card normalized to Default Store -> allowed on Default Store, REJECTED on Store B!
            var defaultStoreSwitch = await subService.UpdatePaymentMethodAsync(stripeSub.Id, legacyDefaultCard.Id);
            defaultStoreSwitch.Success.ShouldBeTrue(string.Join("; ", defaultStoreSwitch.Messages.Select(m => m.Message)));
        }

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var storeBSub = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
            {
                CustomerId = customer.Id,
                ProductId = product.Id,
                PaymentProviderAlias = "stripe",
                PlanName = "Store B Sub",
                UnitAmount = 50m,
                CurrencyCode = "USD",
                Quantity = 1,
                StoreId = storeB.Id
            })).ResultObject!;

            // The card is known to be saved with the shared account
            var card = await _fixture.DbContext.SavedPaymentMethods.SingleAsync(m => m.Id == legacyDefaultCard.Id);
            card.ExtendedData = new Dictionary<string, object> { [Constants.ExtendedDataKeys.SavedPaymentMethodStoreScopeStamped] = true };
            await _fixture.DbContext.SaveChangesAsync();
            var crossStoreCardSwitch = await subService.UpdatePaymentMethodAsync(storeBSub.Id, legacyDefaultCard.Id);
            crossStoreCardSwitch.Success.ShouldBeFalse();
        }
    }

    #endregion

    #region 8. Agent 5 P0-3 & P1-9: SubscriptionCheckoutHandler GiftCard+$0 Vault & Multi-Item Shipping Re-Quote

    [Fact]
    public async Task SubscriptionCheckoutHandler_GiftCardSettlingZeroDollarVaultedPayment_AndMultiItemOrderShippingRequote()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("US WH", "US");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);
        var shipOpt = data.CreateShippingOption("Weight Tiered", warehouse, fixedCost: 5m);
        shipOpt.ProviderKey = "flat-rate";
        shipOpt.SetShippingWeightTiers(
        [
            new ShippingWeightTier
            {
                ShippingOptionId = shipOpt.Id,
                CountryCode = "US",
                MinWeightKg = 5m,
                MaxWeightKg = null,
                Surcharge = 25m // Single light sub (1kg) => $5; Combined order with heavy 10kg machine => $30!
            }
        ]);

        var subRoot = data.CreateProductRoot("Coffee Sub");
        subRoot.IsSubscriptionProduct = true;
        var subProduct = data.CreateProduct("Coffee Sub - 1kg", subRoot, price: 25m);
        subProduct.PackageConfigurations = [new ProductPackage { Weight = 1m }];

        var oneTimeRoot = data.CreateProductRoot("Heavy Espresso Machine");
        var oneTimeProduct = data.CreateProduct("Heavy Espresso Machine", oneTimeRoot, price: 300m);
        oneTimeProduct.PackageConfigurations = [new ProductPackage { Weight = 10m }];

        var customer = data.CreateCustomer("gc-vault@example.com", "Ada", "Lovelace");
        customer.MemberKey = Guid.NewGuid(); // Checkout sells subscriptions to account holders only
        var savedStripeCard = new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            ProviderAlias = "stripe",
            ProviderCustomerId = "cus_gc_vault",
            ProviderMethodId = "pm_gc_vault_1",
            MethodType = SavedPaymentMethodType.Card,
            DisplayLabel = "Visa 4242",
            IsDefault = true
        };
        _fixture.DbContext.SavedPaymentMethods.Add(savedStripeCard);

        var invoice = data.CreateInvoice(customer.Email, total: 355m, customer: customer);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        invoice.SubTotal = 325m;
        invoice.AdjustedSubTotal = 325m;
        invoice.Tax = 0m;
        invoice.Total = 355m;
        invoice.ShippingAddress = new Address
        {
            AddressOne = "1 Main St",
            TownCity = "Austin",
            PostalCode = "78701",
            CountryCode = "US"
        };

        // Single owning order with TWO physical items and combined $30 shipping
        var order = data.CreateOrder(invoice, warehouse, shipOpt, OrderStatus.ReadyToFulfill);
        order.ShippingCost = 30m;
        var subLine = data.CreateLineItem(order, subProduct, quantity: 1, amount: 25m, isTaxable: false, taxRate: 0m);
        subLine.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
        subLine.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingInterval] = BillingInterval.Monthly.ToString();
        subLine.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingIntervalCount] = 1;
        data.CreateLineItem(order, oneTimeProduct, quantity: 1, amount: 300m, isTaxable: false, taxRate: 0m);

        // Payment 1: Captured $0 vaulted Stripe payment (recorded before GiftCard settles balance)
        var zeroVaultPayment = data.CreatePayment(invoice, amount: 0m, currencyCode: "USD");
        zeroVaultPayment.PaymentProviderAlias = "stripe";
        zeroVaultPayment.PaymentSuccess = true;
        zeroVaultPayment.PaymentType = PaymentType.Payment;
        zeroVaultPayment.CaptureStatus = PaymentCaptureStatus.Captured;

        // Payment 2: GiftCard payment settling the full $355 balance to Paid
        var giftCardPayment = data.CreatePayment(invoice, amount: 355m, currencyCode: "USD");
        giftCardPayment.PaymentProviderAlias = Constants.PaymentProviders.Aliases.GiftCard;
        giftCardPayment.PaymentSuccess = true;
        giftCardPayment.PaymentType = PaymentType.Payment;
        giftCardPayment.CaptureStatus = PaymentCaptureStatus.Captured;

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        CreateSubscriptionParameters? capturedCreateParams = null;
        var subServiceMock = new Mock<ISubscriptionService>();
        subServiceMock
            .Setup(s => s.CreateSubscriptionAsync(It.IsAny<CreateSubscriptionParameters>(), It.IsAny<CancellationToken>()))
            .Callback((CreateSubscriptionParameters p, CancellationToken _) => capturedCreateParams = p)
            .ReturnsAsync(new CrudResult<Subscription> { ResultObject = new Subscription { Id = Guid.NewGuid() } });

        var handler = new SubscriptionCheckoutHandler(
            _fixture.GetService<IInvoiceService>(),
            subServiceMock.Object,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            NullLogger<SubscriptionCheckoutHandler>.Instance,
            savedPaymentMethodService: _fixture.GetService<ISavedPaymentMethodService>(),
            currencyService: _fixture.GetService<ICurrencyService>(),
            taxService: _fixture.GetService<ITaxService>(),
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            storeContext: _fixture.GetService<IStoreContext>(),
            multiStoreService: _fixture.GetService<IMerchelloMultiStoreService>(),
            paymentService: _fixture.GetService<IPaymentService>(),
            shippingCostResolver: _fixture.GetService<IShippingCostResolver>());

        // Trigger handler with the GiftCard payment that settled the invoice to Paid!
        await handler.HandleAsync(new PaymentCreatedNotification(giftCardPayment), CancellationToken.None);

        capturedCreateParams.ShouldNotBeNull();
        // Agent 5 P0-3: Resolved Stripe provider and vaulted method from the $0 primary payment
        capturedCreateParams!.PaymentProviderAlias.ShouldBe("stripe");
        capturedCreateParams.SavedPaymentMethodId.ShouldBe(savedStripeCard.Id);
        capturedCreateParams.ProviderCustomerId.ShouldBe("cus_gc_vault");
        capturedCreateParams.ProviderPaymentMethodId.ShouldBe("pm_gc_vault_1");
        // Agent 5 P1-9: Multi-item order re-quoted single-item shipping ($5 for 1kg coffee) instead of copying $30!
        capturedCreateParams.InitialShippingCost.ShouldBe(5m);
    }

    #endregion

    private SubscriptionService CreateSubscriptionService(
        bool pricesIncludeTax = false,
        string storeCurrencyCode = "USD",
        string defaultShippingCountry = "US",
        IPaymentProviderManager? paymentProviderManager = null,
        IFulfilmentSubmissionService? fulfilmentSubmissionService = null,
        ITaxProviderManager? taxProviderManager = null)
    {
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings
                {
                    StoreCurrencyCode = storeCurrencyCode,
                    PricesIncludeTax = pricesIncludeTax,
                    DefaultShippingCountry = defaultShippingCountry,
                    InvoiceNumberPrefix = "INV-"
                }
            });

        return new SubscriptionService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<SubscriptionFactory>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<PaymentFactory>(),
            paymentProviderManager ?? _fixture.GetService<IPaymentProviderManager>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            NullLogger<SubscriptionService>.Instance,
            storeSettingsService: storeSettingsMock.Object,
            storeContext: _fixture.GetService<IStoreContext>(),
            orderFactory: _fixture.GetService<OrderFactory>(),
            taxService: _fixture.GetService<ITaxService>(),
            invoiceNumberGenerator: _fixture.GetService<IInvoiceNumberGenerator>(),
            inventoryService: _fixture.GetService<IInventoryService>(),
            digitalProductService: _fixture.GetService<IDigitalProductService>(),
            fulfilmentSubmissionService: fulfilmentSubmissionService,
            shippingCostResolver: _fixture.GetService<IShippingCostResolver>(),
            taxProviderManager: taxProviderManager ?? _fixture.GetService<ITaxProviderManager>(),
            taxCalculationService: _fixture.GetService<ITaxCalculationService>());
    }
}
