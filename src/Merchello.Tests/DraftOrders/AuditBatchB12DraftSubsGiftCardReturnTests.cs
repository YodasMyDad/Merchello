using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.GiftCards.Handlers;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.DraftOrders;

[Collection("Integration Tests")]
public class AuditBatchB12DraftSubsGiftCardReturnTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB12DraftSubsGiftCardReturnTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    // =========================================================================
    // S07-03: Draft Order stale locked basket & quote revision validation
    // =========================================================================

    [Fact]
    public async Task S07_03_DraftOrderEdit_RebuildsStaleBasketOnReload_AndBlocksStaleBasketConversion()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var checkoutService = _fixture.GetService<ICheckoutService>();
        var checkoutSessionService = _fixture.GetService<ICheckoutSessionService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Quote Warehouse", "US");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        shippingOption.SetShippingCosts([new Core.Shipping.Models.ShippingCost { CountryCode = "US", Cost = 5m }]);
        var customer = builder.CreateCustomer("stale-quote@example.com");
        var root = builder.CreateProductRoot("Custom Machine");
        var product = builder.CreateProduct("Custom Machine", root, price: 1000m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 5, reservedStock: 0, trackStock: true);
        await builder.SaveChangesAsync();

        var address = new AddressDto
        {
            Name = "Buyer",
            AddressOne = "100 Main St",
            TownCity = "Austin",
            PostalCode = "78701",
            CountryCode = "US",
            Email = customer.Email
        };

        // 1. Merchant creates draft with typo ($10 instead of $1,000) and sends payment link
        var draftRes = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            CurrencyCode = "USD",
            BillingAddress = address,
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = shippingOption.Id,
            ShippingAmount = 5m,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = product.Id,
                    WarehouseId = warehouse.Id,
                    Sku = product.Sku,
                    Name = "Custom Machine",
                    Quantity = 1,
                    UnitPrice = 10m,
                    IsTaxable = false
                }
            ]
        });
        draftRes.Success.ShouldBeTrue();
        var draft = draftRes.ResultObject!;

        var linkRes = await draftService.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters
        {
            DraftOrderId = draft.Id,
            BaseOriginUrl = "https://shop.test"
        });
        linkRes.Success.ShouldBeTrue();
        var token = linkRes.ResultObject!.Token;

        var controller = new DraftOrderCheckoutController(
            draftService,
            checkoutService,
            checkoutSessionService,
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", EnableCheckout = true }),
            invoiceService: invoiceService);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        // 2. Buyer starts checkout -> receives locked $10 basket
        var start1 = await controller.StartDraftCheckout(token, CancellationToken.None);
        var ok1 = start1.ShouldBeOfType<OkObjectResult>();
        var staleBasketId = (Guid)ok1.Value!.GetType().GetProperty("basketId")!.GetValue(ok1.Value)!;
        var staleBasket = (await checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = staleBasketId }))!;
        staleBasket.SubTotal.ShouldBe(10m);

        var staleSession = await checkoutSessionService.GetSessionAsync(staleBasket.Id);
        var grouping = await checkoutService.GetOrderGroupsAsync(new GetOrderGroupsParameters
        {
            Basket = staleBasket,
            Session = staleSession
        });
        grouping.Success.ShouldBeTrue();
        staleSession.SelectedShippingOptions = new Dictionary<Guid, string>
        {
            [grouping.Groups[0].GroupId] = $"so:{shippingOption.Id}"
        };

        // 3. Merchant spots typo and updates draft to $1,000
        var updateRes = await draftService.UpdateAsync(draft.Id, new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            CurrencyCode = "USD",
            BillingAddress = address,
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = shippingOption.Id,
            ShippingAmount = 5m,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = product.Id,
                    WarehouseId = warehouse.Id,
                    Sku = product.Sku,
                    Name = "Custom Machine",
                    Quantity = 1,
                    UnitPrice = 1000m,
                    IsTaxable = false
                }
            ]
        });
        updateRes.Success.ShouldBeTrue();
        updateRes.ResultObject!.SubTotal.ShouldBe(1000m);

        // 4. Attempting to convert the stale $10 basket directly MUST fail with stale-quote error
        var staleInvoiceRes = await invoiceService.CreateOrderFromBasketAsync(staleBasket, staleSession);
        staleInvoiceRes.Success.ShouldBeFalse();
        staleInvoiceRes.Messages.ShouldContain(m => m.Message!.Contains("updated", StringComparison.OrdinalIgnoreCase));

        // 5. Re-invoking StartDraftCheckout with the stale basket cookie MUST rebuild a fresh $1,000 basket
        _fixture.MockHttpContext.HttpContext!.Items.Remove("merchello:Basket");
        _fixture.MockHttpContext.HttpContext.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={staleBasket.Id}";
        var start2 = await controller.StartDraftCheckout(token, CancellationToken.None);
        var ok2 = start2.ShouldBeOfType<OkObjectResult>();
        var freshBasketId = (Guid)ok2.Value!.GetType().GetProperty("basketId")!.GetValue(ok2.Value)!;
        freshBasketId.ShouldNotBe(staleBasketId);

        var freshBasket = (await checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = freshBasketId }))!;
        freshBasket.SubTotal.ShouldBe(1000m);
    }

    // =========================================================================
    // S07-04: Subscription shipping address change 0% -> taxable tax guard
    // =========================================================================

    [Fact]
    public async Task S07_04_SubscriptionAddressChange_FromZeroTaxToTaxable_BlockedForGatewayAndRepricedForManual()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard Sales Tax", 0m);
        var warehouse = builder.CreateWarehouse("Main Warehouse", "US");
        builder.AddServiceRegion(warehouse, "US");
        builder.AddServiceRegion(warehouse, "GB");
        var shippingOption = builder.CreateShippingOption("Flat Shipping", warehouse, fixedCost: 5m);
        shippingOption.SetShippingCosts(
        [
            new Core.Shipping.Models.ShippingCost { CountryCode = "US", Cost = 5m },
            new Core.Shipping.Models.ShippingCost { CountryCode = "GB", Cost = 5m }
        ]);
        var root = builder.CreateProductRoot("Coffee Box", taxGroup);
        var product = builder.CreateProduct("Coffee Box", root, price: 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 50, reservedStock: 0, trackStock: true);
        var customer = builder.CreateCustomer("sub-tax@example.com");
        var stripeSub = new Subscription
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Monthly Coffee",
            Status = SubscriptionStatus.Active,
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Quantity = 1,
            Amount = 100m,
            CurrencyCode = "USD",
            PaymentProviderAlias = "stripe",
            ProviderSubscriptionId = "sub_stripe_1",
            ShippingAddress = new Address
            {
                Name = "Alice",
                AddressOne = "100 Burnside St",
                TownCity = "Portland",
                CountyState = new CountyState { Name = "Oregon", RegionCode = "OR" },
                PostalCode = "97209",
                CountryCode = "US"
            },
            // Initial signup was 0%-tax US-OR, so SubscriptionTaxIncludedInRenewal is NOT set (false)
            ExtendedData = []
        };
        var manualDynamicVatSub = new Subscription
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Monthly Coffee",
            Status = SubscriptionStatus.Active,
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Quantity = 1,
            Amount = 83.33m, // VAT-stripped export amount (£100 / 1.20)
            CurrencyCode = "GBP",
            PaymentProviderAlias = "manual",
            ProviderSubscriptionId = "sub_manual_1",
            ShippingAddress = new Address
            {
                Name = "Alice",
                AddressOne = "100 Burnside St",
                TownCity = "Portland",
                CountyState = new CountyState { Name = "Oregon", RegionCode = "OR" },
                PostalCode = "97209",
                CountryCode = "US"
            },
            ExtendedData = []
        };
        await builder.SaveChangesAsync();

        await using (var db = _fixture.CreateDbContext())
        {
            db.TaxGroupRates.AddRange(
                new TaxGroupRate { Id = Guid.NewGuid(), TaxGroupId = taxGroup.Id, CountryCode = "US", RegionCode = "OR", TaxPercentage = 0m },
                new TaxGroupRate { Id = Guid.NewGuid(), TaxGroupId = taxGroup.Id, CountryCode = "US", RegionCode = "CA", TaxPercentage = 10m },
                new TaxGroupRate { Id = Guid.NewGuid(), TaxGroupId = taxGroup.Id, CountryCode = "GB", RegionCode = null, TaxPercentage = 20m });
            db.Subscriptions.Add(stripeSub);
            db.Subscriptions.Add(manualDynamicVatSub);
            await db.SaveChangesAsync();
        }

        // Case 1: Net-priced store — moving Stripe subscription from 0% US-OR -> 10% US-CA MUST be blocked
        var netSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        netSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings { StoreCurrencyCode = "USD", PricesIncludeTax = false }
            });

        var netSubService = CreateSubscriptionService(netSettingsMock.Object);
        var stripeMove = await netSubService.UpdateShippingAddressAsync(
            stripeSub.Id,
            new Address
            {
                Name = "Alice",
                AddressOne = "1 Market St",
                TownCity = "San Francisco",
                CountyState = new CountyState { Name = "California", RegionCode = "CA" },
                PostalCode = "94105",
                CountryCode = "US"
            });
        stripeMove.Success.ShouldBeFalse();
        stripeMove.Messages.ShouldContain(m => m.Message!.Contains("tax jurisdiction", StringComparison.OrdinalIgnoreCase));

        // Case 2: Gross-priced store + EnableCrossBorderDynamicVat = true — moving VAT-stripped US export to 20% GB
        var grossDynamicSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        grossDynamicSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings
                {
                    StoreCurrencyCode = "GBP",
                    PricesIncludeTax = true,
                    EnableCrossBorderDynamicVat = true
                }
            });

        var grossSubService = CreateSubscriptionService(grossDynamicSettingsMock.Object);
        var gatewayCrossBorderMove = await grossSubService.UpdateShippingAddressAsync(
            stripeSub.Id,
            new Address
            {
                Name = "Alice",
                AddressOne = "10 Downing St",
                TownCity = "London",
                PostalCode = "SW1A 2AA",
                CountryCode = "GB"
            });
        gatewayCrossBorderMove.Success.ShouldBeFalse();

        // Manual subscription reprices +20% (£83.33 -> £100.00) and stamps SubscriptionTaxIncludedInRenewal = true
        var manualCrossBorderMove = await grossSubService.UpdateShippingAddressAsync(
            manualDynamicVatSub.Id,
            new Address
            {
                Name = "Alice",
                AddressOne = "10 Downing St",
                TownCity = "London",
                PostalCode = "SW1A 2AA",
                CountryCode = "GB"
            });
        manualCrossBorderMove.Success.ShouldBeTrue(string.Join("; ", manualCrossBorderMove.Messages.Select(m => m.Message)));
        manualCrossBorderMove.ResultObject!.Amount.ShouldBe(100.00m);
        manualCrossBorderMove.ResultObject.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.SubscriptionTaxIncludedInRenewal).ShouldBeTrue();
    }

    // =========================================================================
    // S07-05: GiftCardRefundClawbackHandler must ignore RMA Store Credit cards
    // =========================================================================

    [Fact]
    public async Task S07_05_GiftCardRefundClawbackHandler_DoesNotCancelOrSuspendRmaStoreCreditCard()
    {
        var paymentService = _fixture.GetService<IPaymentService>();
        var giftCardService = _fixture.GetService<IGiftCardService>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("rma-clawback@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        var payment = builder.CreatePayment(invoice, amount: 100m, paymentMethod: "manual");
        payment.TransactionId = "pay_clawback_100";
        payment.PaymentProviderAlias = "manual";
        payment.CurrencyCode = "USD";
        payment.CaptureStatus = PaymentCaptureStatus.Captured;
        payment.PaymentSuccess = true;
        await builder.SaveChangesAsync();

        // Create a real RMA row so ReturnId FK is valid
        var rmaId = Guid.NewGuid();
        await using (var db = _fixture.CreateDbContext())
        {
            db.Returns.Add(new Return
            {
                Id = rmaId,
                InvoiceId = invoice.Id,
                CustomerId = customer.Id,
                RmaNumber = "RMA-CLAWBACK-1",
                Status = ReturnStatus.Completed,
                RefundAmount = 40m,
                DateCreated = DateTime.UtcNow,
                DateUpdated = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Issue a $40 RMA Store Credit card stamped with SourceInvoiceId = invoice.Id and ReturnId = rmaId
        var storeCreditRes = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 40m,
            CurrencyCode = "USD",
            CardType = GiftCardType.StoreCredit,
            ActivateImmediately = true,
            IssuedToCustomerId = customer.Id,
            SourceInvoiceId = invoice.Id,
            ReturnId = rmaId,
            PerformedBy = "Backoffice"
        });
        storeCreditRes.Success.ShouldBeTrue();
        var storeCreditCard = storeCreditRes.ResultObject!;

        // Now record a $65 manual cash refund on the same invoice (which previously exceeded 100 - 40 = 60!)
        var refundRes = await paymentService.RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = payment.Id,
            Amount = 65m,
            Reason = "Cash refund for second item + shipping"
        });
        refundRes.Success.ShouldBeTrue(string.Join("; ", refundRes.Messages.Select(m => m.Message)));

        var handler = new GiftCardRefundClawbackHandler(
            scopeProvider,
            paymentService,
            giftCardService,
            NullLogger<GiftCardRefundClawbackHandler>.Instance);

        await handler.HandleAsync(new PaymentRefundedNotification(payment, refundRes.ResultObject!), CancellationToken.None);

        var reloadedCard = await giftCardService.GetGiftCardAsync(storeCreditCard.Id);
        reloadedCard.ShouldNotBeNull();
        reloadedCard.Status.ShouldBe(GiftCardStatus.Active);
        reloadedCard.CurrentBalance.ShouldBe(40m);
    }

    // =========================================================================
    // S01-06: MerchelloDbContext auto-rotates GiftCard & Return ConcurrencyStamp
    // =========================================================================

    [Fact]
    public async Task S01_06_MerchelloDbContext_AutoRotatesGiftCardAndReturnConcurrencyStamp_AndDetectsConflicts()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("stamp-rotate@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 50m, customer: customer);
        await builder.SaveChangesAsync();

        var giftCardId = Guid.NewGuid();
        var returnId = Guid.NewGuid();
        await using (var seedDb = _fixture.CreateDbContext())
        {
            seedDb.GiftCards.Add(new GiftCard
            {
                Id = giftCardId,
                Code = "GC-STAMP-TEST-1",
                InitialBalance = 50m,
                CurrentBalance = 50m,
                CurrencyCode = "USD",
                Status = GiftCardStatus.Active,
                RecipientEmail = "original@example.com",
                DateCreated = DateTime.UtcNow,
                DateUpdated = DateTime.UtcNow
            });
            seedDb.Returns.Add(new Return
            {
                Id = returnId,
                InvoiceId = invoice.Id,
                CustomerId = customer.Id,
                RmaNumber = "RMA-STAMP-1",
                Status = ReturnStatus.Received,
                CustomerNotes = "Original note",
                DateCreated = DateTime.UtcNow,
                DateUpdated = DateTime.UtcNow
            });
            await seedDb.SaveChangesAsync();
        }

        await using var ctxA = _fixture.CreateDbContext();
        await using var ctxB = _fixture.CreateDbContext();

        var cardA = await ctxA.GiftCards.SingleAsync(g => g.Id == giftCardId);
        var cardB = await ctxB.GiftCards.SingleAsync(g => g.Id == giftCardId);
        var retA = await ctxA.Returns.SingleAsync(r => r.Id == returnId);
        var retB = await ctxB.Returns.SingleAsync(r => r.Id == returnId);

        cardA.ConcurrencyStamp.ShouldNotBeNullOrWhiteSpace();
        retA.ConcurrencyStamp.ShouldNotBeNullOrWhiteSpace();
        var originalCardStamp = cardA.ConcurrencyStamp;
        var originalReturnStamp = retA.ConcurrencyStamp;

        // Modify in Context A WITHOUT manually setting ConcurrencyStamp
        cardA.RecipientEmail = null;
        retA.CustomerNotes = string.Empty;
        await ctxA.SaveChangesAsync();

        cardA.ConcurrencyStamp.ShouldNotBe(originalCardStamp);
        retA.ConcurrencyStamp.ShouldNotBe(originalReturnStamp);

        // Concurrent save in Context B holding stale ConcurrencyStamp MUST throw DbUpdateConcurrencyException
        cardB.RecipientEmail = "concurrent@example.com";
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => ctxB.SaveChangesAsync());

        await using var ctxC = _fixture.CreateDbContext();
        var retC = await ctxC.Returns.SingleAsync(r => r.Id == returnId);
        retC.ConcurrencyStamp.ShouldBe(retA.ConcurrencyStamp);

        // Verify Return conflict separately in a clean context holding the original stamp
        ctxB.ChangeTracker.Clear();
        ctxB.Attach(retB);
        ctxB.Entry(retB).Property(r => r.ConcurrencyStamp).OriginalValue = originalReturnStamp;
        retB.CustomerNotes = "Stale overwrite";
        ctxB.Entry(retB).Property(r => r.CustomerNotes).IsModified = true;
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => ctxB.SaveChangesAsync());
    }

    // =========================================================================
    // S07-07: ReturnService atomic DB claim + default-store exchange equivalence
    // =========================================================================

    [Fact]
    public async Task S07_07_ReturnService_ActiveSettlementClaimBlocksConcurrentNode_AndDefaultStoreExchangeAllowsNullVsDefaultId()
    {
        var returnService = _fixture.GetService<IReturnService>();
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var defaultStore = await multiStoreService.GetDefaultStoreAsync();
        if (defaultStore == null)
        {
            await using var storeDb = _fixture.CreateDbContext();
            var seededStore = new MerchelloStore
            {
                Id = Guid.NewGuid(),
                StoreKey = Constants.MultiStore.DefaultStoreKey,
                DisplayName = "Default Store",
                IsDefault = true,
                IsActive = true
            };
            storeDb.MerchelloStores.Add(seededStore);
            await storeDb.SaveChangesAsync();
            defaultStore = await multiStoreService.GetDefaultStoreAsync();
        }
        defaultStore.ShouldNotBeNull();

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("rma-exchange@example.com");

        // Legacy default-store invoice with StoreId == null
        var originalInvoice = builder.CreateInvoice(customer.Email, total: 50m, customer: customer);
        originalInvoice.StoreId = null;
        originalInvoice.CurrencyCode = "USD";
        originalInvoice.StoreCurrencyCode = "USD";
        var originalPayment = builder.CreatePayment(originalInvoice, amount: 50m, paymentMethod: "manual");
        originalPayment.PaymentProviderAlias = "manual";
        originalPayment.CurrencyCode = "USD";
        originalPayment.CaptureStatus = PaymentCaptureStatus.Captured;
        originalPayment.PaymentSuccess = true;

        // Newly created exchange invoice carrying StoreId == defaultStore.Id
        var exchangeInvoice = builder.CreateInvoice(customer.Email, total: 50m, customer: customer);
        exchangeInvoice.StoreId = defaultStore.Id;
        exchangeInvoice.CurrencyCode = "USD";
        exchangeInvoice.StoreCurrencyCode = "USD";
        await builder.SaveChangesAsync();

        var activeClaimReturnId = Guid.NewGuid();
        var exchangeReturnId = Guid.NewGuid();
        await using (var db = _fixture.CreateDbContext())
        {
            db.Returns.Add(new Return
            {
                Id = activeClaimReturnId,
                InvoiceId = originalInvoice.Id,
                CustomerId = customer.Id,
                StoreId = null,
                RmaNumber = "RMA-CLAIM-1",
                Status = ReturnStatus.Processing,
                ReturnType = ReturnType.Refund,
                CurrencyCode = "USD",
                RefundAmount = 50m,
                // Active settlement claim held by Node A
                ConcurrencyStamp = $"settle:{Guid.NewGuid():N}",
                DateCreated = DateTime.UtcNow,
                DateUpdated = DateTime.UtcNow
            });
            db.Returns.Add(new Return
            {
                Id = exchangeReturnId,
                InvoiceId = originalInvoice.Id,
                CustomerId = customer.Id,
                StoreId = null,
                RmaNumber = "RMA-EXCH-1",
                Status = ReturnStatus.Received,
                ReturnType = ReturnType.Exchange,
                CurrencyCode = "USD",
                RefundAmount = 0m,
                DateCreated = DateTime.UtcNow,
                DateUpdated = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // 1. Node B trying cross-method StoreCredit settlement while Node A holds active claim MUST be blocked
        var blockedRes = await returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = activeClaimReturnId,
            ReturnTypeOverride = ReturnType.StoreCredit,
            OverrideRefundAmount = 50m
        });
        blockedRes.Success.ShouldBeFalse();
        blockedRes.Messages.ShouldContain(m => m.Message!.Contains("already in progress", StringComparison.OrdinalIgnoreCase));

        // 2. Default-store exchange with original StoreId = null and exchange StoreId = defaultStore.Id MUST succeed
        var exchangeRes = await returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = exchangeReturnId,
            ReturnTypeOverride = ReturnType.Exchange,
            ExchangeInvoiceId = exchangeInvoice.Id
        });
        exchangeRes.Success.ShouldBeTrue(string.Join("; ", exchangeRes.Messages.Select(m => m.Message)));
        exchangeRes.ResultObject!.Status.ShouldBe(ReturnStatus.Completed);
        exchangeRes.ResultObject.ExchangeInvoiceId.ShouldBe(exchangeInvoice.Id);
    }

    private SubscriptionService CreateSubscriptionService(IMerchelloStoreSettingsService storeSettingsService)
    {
        return new SubscriptionService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<Core.Subscriptions.Factories.SubscriptionFactory>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<Core.Payments.Factories.PaymentFactory>(),
            _fixture.GetService<Core.Payments.Providers.Interfaces.IPaymentProviderManager>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<Core.ExchangeRates.Services.Interfaces.IExchangeRateCache>(),
            _fixture.GetService<Core.Notifications.Interfaces.IMerchelloNotificationPublisher>(),
            NullLogger<SubscriptionService>.Instance,
            storeSettingsService: storeSettingsService,
            orderFactory: _fixture.GetService<OrderFactory>(),
            taxService: _fixture.GetService<Core.Accounting.Services.Interfaces.ITaxService>(),
            invoiceNumberGenerator: _fixture.GetService<Core.Accounting.Services.Interfaces.IInvoiceNumberGenerator>(),
            shippingCostResolver: _fixture.GetService<Core.Shipping.Services.Interfaces.IShippingCostResolver>());
    }
}
