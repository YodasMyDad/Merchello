using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Handlers;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Factories;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// S14-05: Real file-backed SQLite WAL + <c>BEGIN DEFERRED</c> financial race-condition tests using
/// <see cref="DeferredWalConcurrencyFixture"/> (independent pooled connections per scope, zero eager
/// lock serialization on <c>CreateScope()</c>) with deterministic barrier synchronization:
/// 1. Same-basket concurrent <see cref="InvoiceService.CreateOrderFromBasketAsync"/> (S04-02)
/// 2. Cross-basket concurrent Gift Card redemption on the same $50 card for $40 each (S05-03)
/// 3. Concurrent B2B Purchase Order checkouts ($600 + $600) against a $1,000 credit limit (S07-02)
/// </summary>
public class FinancialRaceConditionTests
{
    private static readonly IOptions<MerchelloSettings> DefaultSettings =
        Options.Create(new MerchelloSettings
        {
            StoreCurrencyCode = "USD",
            DefaultShippingCountry = "US"
        });

    [Fact]
    public async Task S14_05_SameBasket_ConcurrentCreateOrderFromBasketAsync_UnderDeferredWal_CreatesSingleInvoiceOnly()
    {
        using var wal = await DeferredWalConcurrencyFixture.CreateAsync();
        var (invoiceService, _, _, _, _, basket, session) = await BuildWalCommerceHarnessAsync(
            wal,
            sku: "WAL-RACE-BASKET",
            unitPrice: 75m,
            stock: 20);

        // 1. Concurrent unpaid invoice creation: serialized via BasketCheckoutLocks, superseding prior unpaid
        //    invoices and releasing their reservations so exactly 1 active invoice and 1 reserved unit remain.
        const int workers = 4;
        using var unpaidReady = new CountdownEvent(workers);
        var unpaidStartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var unpaidTasks = Enumerable.Range(0, workers)
            .Select(_ => Task.Run(async () =>
            {
                unpaidReady.Signal();
                await unpaidStartGate.Task;
                return await invoiceService.CreateOrderFromBasketAsync(basket, session, suppressNotifications: true);
            }))
            .ToArray();

        unpaidReady.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        unpaidStartGate.SetResult();
        var unpaidResults = await Task.WhenAll(unpaidTasks);
        unpaidResults.Count(r => r.Success && r.ResultObject != null).ShouldBeGreaterThanOrEqualTo(1);

        await using (var verifyUnpaidDb = wal.CreateDbContext())
        {
            var activeUnpaid = await verifyUnpaidDb.Invoices
                .AsNoTracking()
                .Where(i => i.BasketId == basket.Id && !i.IsDeleted && !i.IsCancelled)
                .ToListAsync();
            activeUnpaid.Count.ShouldBe(1,
                "Concurrent unpaid same-basket checkouts under WAL must leave at most one active invoice.");

            var pw = await verifyUnpaidDb.ProductWarehouses.AsNoTracking().SingleAsync();
            pw.ReservedStock.ShouldBe(1,
                "Superseded unpaid invoices must release stock so inventory is reserved exactly once.");
        }

        // 2. Concurrent confirmed (PO-settled) same-basket checkout: once the first invoice confirms,
        //    every contending worker MUST fail closed so only 1 confirmed invoice is ever minted.
        using var settledReady = new CountdownEvent(workers);
        var settledStartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var settledTasks = Enumerable.Range(0, workers)
            .Select(i => Task.Run(async () =>
            {
                settledReady.Signal();
                await settledStartGate.Task;
                return await invoiceService.CreateOrderFromBasketAsync(
                    basket,
                    session,
                    purchaseOrder: $"PO-WAL-RACE-{i}",
                    suppressNotifications: true);
            }))
            .ToArray();

        settledReady.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        settledStartGate.SetResult();
        var settledResults = await Task.WhenAll(settledTasks);

        var succeeded = settledResults.Where(r => r.Success && r.ResultObject != null).ToList();
        succeeded.Count.ShouldBe(1,
            "Once a basket has a confirmed/settled invoice, contending workers under real WAL concurrency must be rejected.");

        await using var verifyDb = wal.CreateDbContext();
        var activeInvoices = await verifyDb.Invoices
            .AsNoTracking()
            .Where(i => i.BasketId == basket.Id && !i.IsDeleted && !i.IsCancelled)
            .ToListAsync();
        activeInvoices.Count.ShouldBe(1);
        activeInvoices[0].Id.ShouldBe(succeeded[0].ResultObject!.Id);

        var finalStock = await verifyDb.ProductWarehouses.AsNoTracking().SingleAsync();
        finalStock.ReservedStock.ShouldBe(1);
    }

    [Fact]
    public async Task S14_05_GiftCard_ConcurrentCrossOrderRedemption_UnderDeferredWal_NeverExceedsBalance()
    {
        using var wal = await DeferredWalConcurrencyFixture.CreateAsync();
        var currencyService = new CurrencyService(DefaultSettings);
        var giftCardFactory = new GiftCardFactory();
        var giftCardService = new GiftCardService(
            wal.ScopeProvider,
            giftCardFactory,
            currencyService,
            Mock.Of<IMerchelloNotificationPublisher>(),
            DefaultSettings,
            NullLogger<GiftCardService>.Instance);

        var created = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 50m,
            CurrencyCode = "USD",
            CardType = GiftCardType.Digital,
            ActivateImmediately = true,
            RecipientEmail = "wal-gc@example.com"
        });
        created.Success.ShouldBeTrue();
        var card = created.ResultObject!;
        var rawCode = card.Code;

        // Seed two separate invoices to prevent single-invoice dedupe and force true cross-order contention
        var customerId = GuidExtensions.NewSequentialGuid;
        var invoiceId1 = GuidExtensions.NewSequentialGuid;
        var invoiceId2 = GuidExtensions.NewSequentialGuid;
        await using (var seedDb = wal.CreateDbContext())
        {
            seedDb.Customers.Add(new Customer
            {
                Id = customerId,
                Email = "wal-gc@example.com",
                FirstName = "WAL",
                LastName = "GiftCard"
            });
            seedDb.Invoices.Add(new Invoice
            {
                Id = invoiceId1,
                CustomerId = customerId,
                InvoiceNumber = "INV-WAL-GC-1",
                CurrencyCode = "USD",
                StoreCurrencyCode = "USD",
                Total = 40m,
                TotalInStoreCurrency = 40m
            });
            seedDb.Invoices.Add(new Invoice
            {
                Id = invoiceId2,
                CustomerId = customerId,
                InvoiceNumber = "INV-WAL-GC-2",
                CurrencyCode = "USD",
                StoreCurrencyCode = "USD",
                Total = 40m,
                TotalInStoreCurrency = 40m
            });
            await seedDb.SaveChangesAsync();
        }

        // Two concurrent $40 redemptions against the same $50 card behind a deterministic barrier
        using var ready = new CountdownEvent(2);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<GiftCardRedemptionResult> RunRedeemAsync(Guid invoiceId, string txRef)
        {
            ready.Signal();
            await startGate.Task;
            return await giftCardService.RedeemAsync(new RedeemGiftCardParameters
            {
                Code = rawCode,
                Amount = 40m,
                CurrencyCode = "USD",
                InvoiceId = invoiceId,
                TransactionReference = txRef
            });
        }

        var t1 = Task.Run(() => RunRedeemAsync(invoiceId1, "wal-tx-1"));
        var t2 = Task.Run(() => RunRedeemAsync(invoiceId2, "wal-tx-2"));

        ready.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        startGate.SetResult();
        var results = await Task.WhenAll(t1, t2);

        var totalRedeemedFromResponses = results.Where(r => r.Success).Sum(r => r.AmountRedeemed);
        totalRedeemedFromResponses.ShouldBeLessThanOrEqualTo(50m);
        results.Count(r => r.Success && r.AmountRedeemed == 40m).ShouldBe(1);

        await using var verifyDb = wal.CreateDbContext();
        var persistedCard = await verifyDb.GiftCards.AsNoTracking().SingleAsync(g => g.Id == card.Id);
        persistedCard.CurrentBalance.ShouldBeGreaterThanOrEqualTo(0m);
        persistedCard.CurrentBalance.ShouldBe(50m - totalRedeemedFromResponses);

        var redemptionRows = await verifyDb.GiftCardTransactions
            .AsNoTracking()
            .Where(t => t.GiftCardId == card.Id && t.TransactionType == GiftCardTransactionType.Redemption)
            .ToListAsync();
        var totalRedeemedInDb = redemptionRows.Sum(t => Math.Abs(t.Amount));
        totalRedeemedInDb.ShouldBeLessThanOrEqualTo(50m);
        totalRedeemedInDb.ShouldBe(totalRedeemedFromResponses);
    }

    [Fact]
    public async Task S14_05_B2bPurchaseOrder_ConcurrentCheckoutsExceedingCreditLimit_UnderDeferredWal_NeverBreachesCap()
    {
        using var wal = await DeferredWalConcurrencyFixture.CreateAsync();
        var (invoiceService, paymentService, customerService, statementService, currencyService, basket1, session1) =
            await BuildWalCommerceHarnessAsync(
                wal,
                sku: "WAL-PO-1",
                unitPrice: 600m,
                stock: 20,
                creditLimit: 1000m);

        var poCustomer = (await customerService.GetByIdAsync(basket1.CustomerId!.Value))!;

        // Build a second distinct $600 basket for the SAME B2B customer (combined = $1,200 > $1,000 limit)
        var (basket2, session2) = await SeedSecondBasketAsync(wal, poCustomer, basket1, "WAL-PO-2", 600m);

        var manualProviderMock = new Mock<IPaymentProvider>();
        manualProviderMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = Constants.PaymentProviders.Aliases.Manual,
            DisplayName = "Manual"
        });
        manualProviderMock.Setup(x => x.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = Constants.PaymentProviders.Aliases.PurchaseOrder,
                DisplayName = "Purchase Order",
                IntegrationType = PaymentIntegrationType.DirectForm
            }
        ]);
        manualProviderMock
            .Setup(x => x.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentResult
            {
                Success = true,
                Status = PaymentResultStatus.Pending,
                SkipPaymentRecording = true
            });

        var paymentProviderManagerMock = new Mock<IPaymentProviderManager>();
        paymentProviderManagerMock
            .Setup(x => x.GetProviderAsync(Constants.PaymentProviders.Aliases.Manual, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(manualProviderMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
                DisplayName = "Manual",
                IsEnabled = true
            }));

        var memberMock = new Mock<MemberIdentityUser>();
        memberMock.Object.Key = poCustomer.MemberKey!.Value;
        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(memberMock.Object);

        var storefrontCtxMock = new Mock<IStorefrontContextService>();
        storefrontCtxMock
            .Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext("USD", "$", 2, 1m, "USD", false, "US", null));
        storefrontCtxMock
            .Setup(s => s.GetBasketAvailabilityAsync(It.IsAny<IReadOnlyList<LineItem>>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BasketLocationAvailability(true, []));
        storefrontCtxMock
            .Setup(s => s.GetBasketAvailabilityAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BasketLocationAvailability(true, []));

        CheckoutPaymentsOrchestrationService BuildOrchestration(Basket targetBasket, CheckoutSession targetSession)
        {
            var httpAccessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
            var checkoutMock = new Mock<ICheckoutService>();
            checkoutMock.Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(targetBasket);
            checkoutMock.Setup(c => c.BasketHasDigitalProductsAsync(It.IsAny<BasketHasDigitalProductsParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
            checkoutMock.Setup(c => c.EnsureBasketCurrencyAsync(It.IsAny<EnsureBasketCurrencyParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(targetBasket);

            var sessionMock = new Mock<ICheckoutSessionService>();
            sessionMock.Setup(s => s.GetSessionAsync(targetBasket.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(targetSession);

            var guardService = new CheckoutPaymentGuardService(
                paymentService,
                checkoutMock.Object,
                sessionMock.Object,
                customerService,
                Mock.Of<IPostPurchaseUpsellService>(),
                Mock.Of<IMediaService>(),
                new MediaUrlGeneratorCollection(() => []),
                memberManagerMock.Object,
                httpAccessor,
                NullLogger<CheckoutPaymentGuardService>.Instance);

            return new CheckoutPaymentsOrchestrationService(
                paymentProviderManagerMock.Object,
                paymentService,
                Mock.Of<ISavedPaymentMethodService>(),
                invoiceService,
                checkoutMock.Object,
                sessionMock.Object,
                customerService,
                storefrontCtxMock.Object,
                Mock.Of<IMerchelloNotificationPublisher>(),
                memberManagerMock.Object,
                httpAccessor,
                guardService,
                Mock.Of<ICheckoutExpressPaymentService>(),
                Mock.Of<ICheckoutSavedPaymentService>(),
                NullLogger<CheckoutPaymentsOrchestrationService>.Instance,
                currencyService: currencyService,
                statementService: statementService);
        }

        var orch1 = BuildOrchestration(basket1, session1);
        var orch2 = BuildOrchestration(basket2, session2);

        using var ready = new CountdownEvent(2);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<CheckoutApiResult> RunPoAsync(CheckoutPaymentsOrchestrationService orch, string poNumber)
        {
            ready.Signal();
            await startGate.Task;
            return await orch.ProcessDirectPaymentAsync(new ProcessDirectPaymentDto
            {
                ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
                MethodAlias = Constants.PaymentProviders.Aliases.PurchaseOrder,
                FormData = new Dictionary<string, string> { ["purchaseOrderNumber"] = poNumber },
                AcceptedTerms = true
            });
        }

        var t1 = Task.Run(() => RunPoAsync(orch1, "WAL-PO-1001"));
        var t2 = Task.Run(() => RunPoAsync(orch2, "WAL-PO-1002"));

        ready.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        startGate.SetResult();
        var results = await Task.WhenAll(t1, t2);

        var okCount = results.Count(r => r.StatusCode == StatusCodes.Status200OK);
        okCount.ShouldBe(1, "Exactly one $600 PO order may succeed against a $1,000 credit limit under concurrent WAL execution.");

        await using var verifyDb = wal.CreateDbContext();
        var activeInvoices = await verifyDb.Invoices
            .AsNoTracking()
            .Where(i => i.CustomerId == poCustomer.Id && !i.IsDeleted && !i.IsCancelled)
            .ToListAsync();
        activeInvoices.Count.ShouldBe(1);
        activeInvoices.Sum(i => i.TotalInStoreCurrency ?? i.Total).ShouldBeLessThanOrEqualTo(1000m);
    }

    private static async Task<(
        InvoiceService InvoiceService,
        PaymentService PaymentService,
        CustomerService CustomerService,
        StatementService StatementService,
        CurrencyService CurrencyService,
        Basket Basket,
        CheckoutSession Session)> BuildWalCommerceHarnessAsync(
        DeferredWalConcurrencyFixture wal,
        string sku,
        decimal unitPrice,
        int stock,
        decimal? creditLimit = null)
    {
        var currencyService = new CurrencyService(DefaultSettings);
        var notificationPublisher = Mock.Of<IMerchelloNotificationPublisher>();

        var warehouseId = GuidExtensions.NewSequentialGuid;
        var shippingOptionId = GuidExtensions.NewSequentialGuid;
        var taxGroupId = GuidExtensions.NewSequentialGuid;
        var productTypeId = GuidExtensions.NewSequentialGuid;
        var productRootId = GuidExtensions.NewSequentialGuid;
        var productId = GuidExtensions.NewSequentialGuid;
        var customerId = GuidExtensions.NewSequentialGuid;
        var memberKey = Guid.NewGuid();

        static Address CreateAddress(string email) => new()
        {
            Name = "WAL Buyer",
            AddressOne = "100 Concurrency Way",
            TownCity = "Austin",
            CountyState = new CountyState { Name = "Texas", RegionCode = "TX" },
            PostalCode = "73301",
            Country = "United States",
            CountryCode = "US",
            Email = email
        };

        var buyerEmail = $"wal-{sku.ToLowerInvariant()}@example.com";

        await using (var seedDb = wal.CreateDbContext())
        {
            seedDb.TaxGroups.Add(new TaxGroup { Id = taxGroupId, Name = "Zero Tax", TaxPercentage = 0m });
            seedDb.ProductTypes.Add(new ProductType { Id = productTypeId, Name = "Default", Alias = "default" });
            seedDb.Warehouses.Add(new Warehouse { Id = warehouseId, Name = "WAL Warehouse" });
            seedDb.ShippingOptions.Add(new ShippingOption
            {
                Id = shippingOptionId,
                WarehouseId = warehouseId,
                Name = "Free Standard",
                FixedCost = 0m
            });
            seedDb.RootProducts.Add(new ProductRoot
            {
                Id = productRootId,
                RootName = $"Root {sku}",
                TaxGroupId = taxGroupId,
                ProductTypeId = productTypeId
            });
            seedDb.Products.Add(new Product
            {
                Id = productId,
                ProductRootId = productRootId,
                Name = $"Variant {sku}",
                Sku = sku,
                Price = unitPrice,
                AvailableForPurchase = true,
                CanPurchase = true
            });
            seedDb.ProductWarehouses.Add(new ProductWarehouse
            {
                ProductId = productId,
                WarehouseId = warehouseId,
                Stock = stock,
                TrackStock = true
            });
            seedDb.Customers.Add(new Customer
            {
                Id = customerId,
                Email = buyerEmail,
                FirstName = "WAL",
                LastName = "Buyer",
                MemberKey = memberKey,
                HasAccountTerms = creditLimit.HasValue,
                CreditLimit = creditLimit,
                PaymentTermsDays = creditLimit.HasValue ? 30 : null
            });
            await seedDb.SaveChangesAsync();
        }

        var lineItemFactory = new LineItemFactory(currencyService);
        var basketLine = LineItemFactory.CreateCustomLineItem(
            Guid.Empty,
            $"Variant {sku}",
            sku,
            unitPrice,
            cost: 0m,
            quantity: 1,
            isTaxable: false,
            taxRate: 0m);
        basketLine.ProductId = productId;
        basketLine.LineItemType = LineItemType.Product;
        basketLine.OrderId = null;

        var basket = new Basket
        {
            Id = GuidExtensions.NewSequentialGuid,
            CustomerId = customerId,
            Currency = "USD",
            CurrencySymbol = "$",
            BillingAddress = CreateAddress(buyerEmail),
            ShippingAddress = CreateAddress(buyerEmail),
            SubTotal = unitPrice,
            Shipping = 0m,
            Tax = 0m,
            Total = unitPrice,
            LineItems = [basketLine]
        };

        await using (var basketDb = wal.CreateDbContext())
        {
            basketDb.Baskets.Add(basket);
            await basketDb.SaveChangesAsync();
        }

        var groupId = Guid.NewGuid();
        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = CreateAddress(buyerEmail),
            ShippingAddress = CreateAddress(buyerEmail),
            ShippingSameAsBilling = true,
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [groupId] = $"so:{shippingOptionId}"
            }
        };

        var shippingServiceMock = new Mock<IShippingService>();
        shippingServiceMock
            .Setup(s => s.GetShippingOptionsForBasket(It.IsAny<GetShippingOptionsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GetShippingOptionsParameters p, CancellationToken _) =>
            {
                var activeGroupId = p.SelectedShippingOptions?.Keys.FirstOrDefault() ?? groupId;
                var shippingItems = p.Basket.LineItems
                    .Where(li => li.LineItemType == LineItemType.Product)
                    .Select(li => new ShippingLineItem
                    {
                        LineItemId = li.Id,
                        Sku = li.Sku ?? sku,
                        Name = li.Name ?? $"Variant {sku}",
                        Quantity = li.Quantity,
                        Amount = li.Amount
                    })
                    .ToList();

                return new ShippingSelectionResult
                {
                    WarehouseGroups =
                    [
                        new WarehouseShippingGroup
                        {
                            GroupId = activeGroupId,
                            WarehouseId = warehouseId,
                            LineItems = shippingItems,
                            AvailableShippingOptions =
                            [
                                new ShippingOptionInfo
                                {
                                    ShippingOptionId = shippingOptionId,
                                    Name = "Free Standard",
                                    Cost = 0m
                                }
                            ],
                            SelectedShippingOptionId = $"so:{shippingOptionId}"
                        }
                    ]
                };
            });

        var customerService = new CustomerService(
            wal.ScopeProvider,
            new CustomerFactory(),
            notificationPublisher,
            NullLogger<CustomerService>.Instance);

        var paymentService = new PaymentService(
            Mock.Of<IPaymentProviderManager>(),
            wal.ScopeProvider,
            new PaymentFactory(currencyService),
            currencyService,
            notificationPublisher,
            Mock.Of<IRateLimiter>(),
            Mock.Of<IPaymentIdempotencyService>(),
            DefaultSettings,
            NullLogger<PaymentService>.Instance);

        var inventoryService = new InventoryService(
            wal.ScopeProvider,
            notificationPublisher,
            Mock.Of<IProductService>(),
            NullLogger<InventoryService>.Instance);

        var taxProviderManagerMock = new Mock<ITaxProviderManager>();
        taxProviderManagerMock
            .Setup(t => t.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.NotTaxed());

        var exchangeRateCacheMock = new Mock<IExchangeRateCache>();
        exchangeRateCacheMock
            .Setup(e => e.GetRateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1m);

        var checkoutDiscountServiceMock = new Mock<ICheckoutDiscountService>();
        checkoutDiscountServiceMock
            .Setup(d => d.RefreshPromotionalDiscountsAsync(
                It.IsAny<Basket>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket b, string? _, CancellationToken _) => new CrudResult<Basket> { ResultObject = b });
        checkoutDiscountServiceMock
            .Setup(d => d.RefreshPromotionalDiscountsAsync(
                It.IsAny<Basket>(),
                It.IsAny<string?>(),
                It.IsAny<decimal?>(),
                It.IsAny<decimal?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket b, string? _, decimal? _, decimal? _, CancellationToken _) => new CrudResult<Basket> { ResultObject = b });

        var taxCalculationService = new TaxCalculationService(currencyService);
        var lineItemService = new LineItemService(currencyService, taxCalculationService, lineItemFactory);

        var invoiceService = new InvoiceService(
            wal.ScopeProvider,
            shippingServiceMock.Object,
            new ShippingCostResolver(),
            Mock.Of<IShippingProviderManager>(),
            inventoryService,
            new DefaultOrderStatusHandler(NullLogger<DefaultOrderStatusHandler>.Instance),
            paymentService,
            customerService,
            new Lazy<ICheckoutDiscountService>(() => checkoutDiscountServiceMock.Object),
            notificationPublisher,
            exchangeRateCacheMock.Object,
            currencyService,
            lineItemService,
            Mock.Of<IDiscountService>(),
            taxProviderManagerMock.Object,
            new InvoiceFactory(currencyService),
            new OrderFactory(),
            lineItemFactory,
            new AddressFactory(),
            DefaultSettings,
            NullLogger<InvoiceService>.Instance);

        var statementService = new StatementService(
            wal.ScopeProvider,
            paymentService,
            currencyService,
            Mock.Of<IPdfService>(),
            DefaultSettings);

        return (invoiceService, paymentService, customerService, statementService, currencyService, basket, session);
    }

    private static async Task<(Basket Basket, CheckoutSession Session)> SeedSecondBasketAsync(
        DeferredWalConcurrencyFixture wal,
        Customer customer,
        Basket templateBasket,
        string sku,
        decimal unitPrice)
    {
        var templateLine = templateBasket.LineItems.Single();
        var basketLine = LineItemFactory.CreateCustomLineItem(
            Guid.Empty,
            $"Variant {sku}",
            sku,
            unitPrice,
            cost: 0m,
            quantity: 1,
            isTaxable: false,
            taxRate: 0m);
        basketLine.ProductId = templateLine.ProductId;
        basketLine.LineItemType = LineItemType.Product;
        basketLine.OrderId = null;

        static Address CloneAddress(Address src) => new()
        {
            Name = src.Name,
            AddressOne = src.AddressOne,
            TownCity = src.TownCity,
            CountyState = new CountyState { Name = src.CountyState.Name, RegionCode = src.CountyState.RegionCode },
            PostalCode = src.PostalCode,
            Country = src.Country,
            CountryCode = src.CountryCode,
            Email = src.Email
        };

        var basket = new Basket
        {
            Id = GuidExtensions.NewSequentialGuid,
            CustomerId = customer.Id,
            Currency = "USD",
            CurrencySymbol = "$",
            BillingAddress = CloneAddress(templateBasket.BillingAddress),
            ShippingAddress = CloneAddress(templateBasket.ShippingAddress),
            SubTotal = unitPrice,
            Shipping = 0m,
            Tax = 0m,
            Total = unitPrice,
            LineItems = [basketLine]
        };

        await using (var db = wal.CreateDbContext())
        {
            db.Baskets.Add(basket);
            await db.SaveChangesAsync();
        }

        Guid shippingOptionId;
        await using (var readDb = wal.CreateDbContext())
        {
            shippingOptionId = (await readDb.ShippingOptions.AsNoTracking().FirstAsync()).Id;
        }

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = CloneAddress(templateBasket.BillingAddress),
            ShippingAddress = CloneAddress(templateBasket.ShippingAddress),
            ShippingSameAsBilling = true,
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [Guid.NewGuid()] = $"so:{shippingOptionId}"
            }
        };

        return (basket, session);
    }
}
