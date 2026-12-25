using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Checkout;

[Collection("Integration Tests")]
public class AuditBatchB04CheckoutIntegrityTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly ICheckoutSessionService _checkoutSessionService;
    private readonly IInvoiceService _invoiceService;
    private readonly IInvoiceEditService _invoiceEditService;
    private readonly IPaymentService _paymentService;
    private readonly ISavedPaymentMethodService _savedPaymentMethodService;
    private readonly ICustomerService _customerService;
    private readonly IShippingService _shippingService;
    private readonly ICurrencyService _currencyService;
    private readonly IStatementService _statementService;
    private readonly IPostPurchaseUpsellService _postPurchaseUpsellService;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public AuditBatchB04CheckoutIntegrityTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();

        _checkoutService = fixture.GetService<ICheckoutService>();
        _checkoutSessionService = fixture.GetService<ICheckoutSessionService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _invoiceEditService = fixture.GetService<IInvoiceEditService>();
        _paymentService = fixture.GetService<IPaymentService>();
        _savedPaymentMethodService = fixture.GetService<ISavedPaymentMethodService>();
        _customerService = fixture.GetService<ICustomerService>();
        _shippingService = fixture.GetService<IShippingService>();
        _currencyService = fixture.GetService<ICurrencyService>();
        _statementService = new Core.Accounting.Services.StatementService(
            fixture.GetService<Umbraco.Cms.Persistence.EFCore.Scoping.IEFCoreScopeProvider<Core.Data.MerchelloDbContext>>(),
            _paymentService,
            _currencyService,
            Mock.Of<IPdfService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }));
        _postPurchaseUpsellService = fixture.GetService<IPostPurchaseUpsellService>();
        _httpContextAccessor = fixture.GetService<IHttpContextAccessor>();
    }

    [Fact]
    public void S04_01_ValidateBasketInvoiceJurisdictionAndTotalsParity_StampedInvoiceWithDriftedJurisdictionOrTotals_ReturnsError()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var basket = _checkoutService.CreateBasket("USD", "$");
        basket.BillingAddress = dataBuilder.CreateTestAddress("buyer@example.com", "US");
        basket.ShippingAddress = dataBuilder.CreateTestAddress("buyer@example.com", "GB");
        basket.SubTotal = 100m;
        basket.Tax = 20m;
        basket.Total = 120m;
        basket.DateUpdated = DateTime.UtcNow.AddMinutes(2);

        var invoice = dataBuilder.CreateInvoice("buyer@example.com", 100m);
        invoice.BasketId = basket.Id;
        invoice.BillingAddress = dataBuilder.CreateTestAddress("buyer@example.com", "US");
        invoice.ShippingAddress = dataBuilder.CreateTestAddress("buyer@example.com", "US");
        invoice.Tax = 0m;
        invoice.TaxInStoreCurrency = 0m;
        invoice.Total = 100m;
        invoice.TotalInStoreCurrency = 100m;
        invoice.DateCreated = DateTime.UtcNow;
        invoice.ExtendedData[Constants.ExtendedDataKeys.CheckoutPaymentProviderAlias] = "stripe";
        invoice.ExtendedData[Constants.ExtendedDataKeys.CheckoutPaymentMethodAlias] = "cards";

        // Even though the invoice is stamped with CheckoutPaymentProviderAlias, shipping country drift must fail parity
        var error = CheckoutInvoicePricingParityHelper.ValidateBasketInvoiceJurisdictionAndTotalsParity(invoice, basket);
        error.ShouldNotBeNull();
        error.ShouldContain("changed");
    }

    [Fact]
    public async Task S07_02_CreateOrderFromBasketAsync_AfterSettledInvoice_AbortsWithoutMintingDuplicateInvoice()
    {
        var (basket, session) = await SeedCheckoutBasketAsync("SKU-B04-SETTLED", 50m, stock: 10);
        await PersistBasketAndSessionAsync(basket, session);

        var firstCreate = await _invoiceService.CreateOrderFromBasketAsync(basket, session, suppressNotifications: true);
        firstCreate.Success.ShouldBeTrue();
        var firstInvoice = firstCreate.ResultObject!;

        // Record a successful payment against the first invoice
        var paymentRes = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = firstInvoice.Id,
            ProviderAlias = "manual",
            MethodAlias = "manual",
            TransactionId = $"tx-{Guid.NewGuid():N}",
            Amount = firstInvoice.Total,
            CurrencyCode = firstInvoice.CurrencyCode,
            CaptureStatus = PaymentCaptureStatus.Captured
        });
        paymentRes.Success.ShouldBeTrue();

        // Attempting to create a second invoice from the same basket snapshot must abort
        var secondCreate = await _invoiceService.CreateOrderFromBasketAsync(basket, session, suppressNotifications: true);
        secondCreate.Success.ShouldBeFalse();

        _fixture.DbContext.ChangeTracker.Clear();
        var count = await _fixture.DbContext.Invoices.CountAsync(i => i.BasketId == basket.Id && !i.IsDeleted);
        count.ShouldBe(1);
    }

    [Fact]
    public async Task S04_02_CompleteZeroTotalCheckout_ConcurrentCalls_CreatesSingleInvoiceOnly()
    {
        var (basket, session) = await SeedCheckoutBasketAsync("SKU-B04-FREE", 0m, stock: 10, shippingCost: 0m);
        await PersistBasketAndSessionAsync(basket, session);

        var orchestration = CreateOrchestrationService();

        var tasks = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => orchestration.CompleteZeroTotalCheckoutAsync(
                new CompleteZeroTotalCheckoutDto { AcceptedTerms = true })))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        results.ShouldAllBe(r => r.StatusCode == StatusCodes.Status200OK);
        var invoiceIds = results
            .Select(r => r.Payload.ShouldBeOfType<ProcessPaymentResultDto>().InvoiceId)
            .Distinct()
            .ToList();
        invoiceIds.Count.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        var persistedInvoices = await _fixture.DbContext.Invoices
            .Where(i => i.BasketId == basket.Id && !i.IsDeleted)
            .ToListAsync();
        persistedInvoices.Count.ShouldBe(1);
    }

    [Fact]
    public async Task S04_02_ProcessDirectPayment_PurchaseOrder_ConcurrentCalls_EnforcesCreditLimit()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var memberKey = Guid.NewGuid();
        var poCustomer = dataBuilder.CreateCustomer("po-b2b@example.com", "B2B", "Corp");
        poCustomer.MemberKey = memberKey;
        poCustomer.HasAccountTerms = true;
        poCustomer.CreditLimit = 1000m;
        poCustomer.PaymentTermsDays = 30;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        SetUpPurchaseOrders();

        // Two distinct baskets of $600 each for the same B2B customer with a $1,000 credit limit
        var (basket1, session1) = await SeedCheckoutBasketAsync("SKU-PO-1", 600m, stock: 10, shippingCost: 0m, customer: poCustomer);
        var (basket2, session2) = await SeedCheckoutBasketAsync("SKU-PO-2", 600m, stock: 10, shippingCost: 0m, customer: poCustomer);
        await PersistBasketAndSessionAsync(basket1, session1);
        await PersistBasketAndSessionAsync(basket2, session2);

        var orch1 = CreatePurchaseOrderCheckout(basket1, session1, memberKey);
        var orch2 = CreatePurchaseOrderCheckout(basket2, session2, memberKey);

        var dto1 = new ProcessDirectPaymentDto
        {
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            MethodAlias = Constants.PaymentProviders.Aliases.PurchaseOrder,
            FormData = new Dictionary<string, string> { ["purchaseOrderNumber"] = "PO-1001" },
            AcceptedTerms = true
        };
        var dto2 = new ProcessDirectPaymentDto
        {
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            MethodAlias = Constants.PaymentProviders.Aliases.PurchaseOrder,
            FormData = new Dictionary<string, string> { ["purchaseOrderNumber"] = "PO-1002" },
            AcceptedTerms = true
        };

        var results = await Task.WhenAll(
            Task.Run(() => orch1.ProcessDirectPaymentAsync(dto1)),
            Task.Run(() => orch2.ProcessDirectPaymentAsync(dto2)));

        results.Count(r => r.StatusCode == StatusCodes.Status200OK && r.Payload is ProcessPaymentResultDto { Success: true }).ShouldBe(1);
        results.Count(r => r.StatusCode == StatusCodes.Status400BadRequest).ShouldBe(1);

        var outstanding = await _statementService.GetOutstandingBalanceAsync(poCustomer.Id);
        outstanding.TotalOutstanding.ShouldBeLessThanOrEqualTo(1000m);
    }

    /// <summary>
    /// An order of somebody else with a look-alike address is kept with this customer's record. The customer does not owe it.
    /// </summary>
    [Theory]
    [InlineData(true, StatusCodes.Status200OK)]
    [InlineData(false, StatusCodes.Status400BadRequest)] // Control: the customer's own unpaid order
    public async Task PurchaseOrder_IsAccepted_WhenOnlyALookAlikesOrderUsesUpTheCredit(bool isLookAlikes, int expectedStatus)
    {
        var data = _fixture.CreateDataBuilder();
        var memberKey = Guid.NewGuid();
        var customer = data.CreateCustomer("jo@strasse.example");
        customer.MemberKey = memberKey;
        customer.HasAccountTerms = true;
        customer.CreditLimit = 1000m;
        customer.PaymentTermsDays = 30;
        var unpaid = data.CreateInvoice(total: 900m, customer: customer);
        unpaid.CurrencyCode = unpaid.StoreCurrencyCode = "USD";
        if (isLookAlikes)
        {
            unpaid.BillingAddress.Email = "jo@straße.example";
            unpaid.ExtendedData[Constants.ExtendedDataKeys.PlacedWithoutAccount] = true;
            unpaid.ExtendedData[Constants.ExtendedDataKeys.PlacedWithOtherAddress] = true;
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        SetUpPurchaseOrders();
        var (basket, session) = await SeedCheckoutBasketAsync("SKU-PO-LOOK", 600m, stock: 10, shippingCost: 0m, customer: customer);
        await PersistBasketAndSessionAsync(basket, session);

        var result = await CreatePurchaseOrderCheckout(basket, session, memberKey).ProcessDirectPaymentAsync(new ProcessDirectPaymentDto
        {
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            MethodAlias = Constants.PaymentProviders.Aliases.PurchaseOrder,
            FormData = new Dictionary<string, string> { ["purchaseOrderNumber"] = "PO-1003" },
            AcceptedTerms = true
        });

        var payload = result.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        result.StatusCode.ShouldBe(expectedStatus, payload.ErrorMessage);
        payload.Success.ShouldBe(isLookAlikes);
        if (!isLookAlikes)
        {
            payload.ErrorMessage.ShouldNotBeNull().ShouldContain("credit limit", Case.Insensitive);
        }
    }

    private void SetUpPurchaseOrders()
    {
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

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync(Constants.PaymentProviders.Aliases.Manual, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(manualProviderMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
                DisplayName = "Manual",
                IsEnabled = true
            }));
    }

    private CheckoutPaymentsOrchestrationService CreatePurchaseOrderCheckout(Basket targetBasket, CheckoutSession targetSession, Guid memberKey)
    {
        var memberMock = new Mock<MemberIdentityUser>();
        memberMock.Object.Key = memberKey;
        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(memberMock.Object);

        var checkoutMock = new Mock<ICheckoutService>();
        checkoutMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(targetBasket);
        checkoutMock
            .Setup(c => c.BasketHasDigitalProductsAsync(It.IsAny<BasketHasDigitalProductsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        checkoutMock
            .Setup(c => c.EnsureBasketCurrencyAsync(It.IsAny<EnsureBasketCurrencyParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(targetBasket);

        var sessionMock = new Mock<ICheckoutSessionService>();
        sessionMock
            .Setup(s => s.GetSessionAsync(targetBasket.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(targetSession);

        var guardService = new CheckoutPaymentGuardService(
            _paymentService,
            checkoutMock.Object,
            sessionMock.Object,
            _customerService,
            _postPurchaseUpsellService,
            new Mock<IMediaService>().Object,
            new MediaUrlGeneratorCollection(() => []),
            memberManagerMock.Object,
            _httpContextAccessor,
            new Mock<ILogger<CheckoutPaymentGuardService>>().Object);

        return new CheckoutPaymentsOrchestrationService(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            _savedPaymentMethodService,
            _invoiceService,
            checkoutMock.Object,
            sessionMock.Object,
            _customerService,
            _fixture.GetService<IStorefrontContextService>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            memberManagerMock.Object,
            _httpContextAccessor,
            guardService,
            CreateExpressService(),
            new Mock<ICheckoutSavedPaymentService>().Object,
            new Mock<ILogger<CheckoutPaymentsOrchestrationService>>().Object,
            statementService: _statementService);
    }

    [Fact]
    public async Task S05_03_ProcessExpressCheckout_ConcurrentCallsSameBasket_CreatesSingleInvoiceAndChargesOnce()
    {
        var (basket, session) = await SeedCheckoutBasketAsync("SKU-B04-EXP", 45m, stock: 10, shippingCost: 5m);
        await PersistBasketAndSessionAsync(basket, session);

        var providerChargeCount = 0;
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe"
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "applepay",
                DisplayName = "Apple Pay",
                IntegrationType = PaymentIntegrationType.Widget,
                IsExpressCheckout = true
            }
        ]);
        providerMock
            .Setup(x => x.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (ExpressCheckoutRequest req, CancellationToken _) =>
            {
                Interlocked.Increment(ref providerChargeCount);
                await Task.Delay(75);
                return ExpressCheckoutResult.Completed($"ch_exp_{Guid.NewGuid():N}", req.Amount);
            });

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "stripe",
                DisplayName = "Stripe",
                IsEnabled = true
            }));

        var expressService = CreateExpressService();
        var request = new ExpressCheckoutRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            PaymentToken = "tok_express_concurrent",
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = session.BillingAddress.Email!,
                FullName = session.BillingAddress.Name,
                ShippingAddress = new ExpressCheckoutAddressDto
                {
                    AddressOne = session.ShippingAddress.AddressOne ?? "123 Test Street",
                    TownCity = session.ShippingAddress.TownCity ?? "London",
                    PostalCode = session.ShippingAddress.PostalCode ?? "SW1A 1AA",
                    CountryCode = session.ShippingAddress.CountryCode ?? "GB"
                },
                BillingAddress = new ExpressCheckoutAddressDto
                {
                    AddressOne = session.BillingAddress.AddressOne ?? "123 Test Street",
                    TownCity = session.BillingAddress.TownCity ?? "London",
                    PostalCode = session.BillingAddress.PostalCode ?? "SW1A 1AA",
                    CountryCode = session.BillingAddress.CountryCode ?? "GB"
                }
            }
        };

        var results = await Task.WhenAll(
            Task.Run(() => expressService.ProcessExpressCheckoutAsync(request)),
            Task.Run(() => expressService.ProcessExpressCheckoutAsync(request)));

        foreach (var r in results)
        {
            var payload = r.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();
            payload.Success.ShouldBeTrue();
        }
        providerChargeCount.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        var invoices = await _fixture.DbContext.Invoices
            .Where(i => i.BasketId == basket.Id && !i.IsDeleted)
            .ToListAsync();
        invoices.Count.ShouldBe(1);
    }

    [Fact]
    public async Task S04_06_GuestOnlyPolicy_BasketCalculationDoesNotApplyMemberTaxExemptionForPhysicalBasket()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard VAT", 20m);
        var warehouse = dataBuilder.CreateWarehouse("UK WH", "GB");
        dataBuilder.AddServiceRegion(warehouse, "GB");
        dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var productRoot = dataBuilder.CreateProductRoot("Physical Item", taxGroup);
        var product = dataBuilder.CreateProduct("Physical Item", productRoot, price: 100m);
        product.Sku = "SKU-GUESTONLY-TAX";
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);

        var exemptMember = dataBuilder.CreateCustomer("guestonly-exempt@example.com", "B2B", "Exempt");
        exemptMember.TaxExempt = true;
        exemptMember.MemberKey = Guid.NewGuid();
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        var runtimeSettings = new MerchelloStoreRuntimeSettings
        {
            Merchello = new MerchelloSettings { StoreCurrencyCode = "USD", DefaultShippingCountry = "GB" },
            Checkout = new CheckoutSettings { GuestCheckoutPolicy = GuestCheckoutPolicy.GuestOnly }
        };
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(runtimeSettings);

        var calcService = new Core.Checkout.Services.BasketCalculationService(
            _fixture.GetService<ILineItemService>(),
            _fixture.GetService<IShippingQuoteService>(),
            _fixture.GetService<IExchangeRateCache>(),
            _currencyService,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", DefaultShippingCountry = "GB" }),
            new Mock<ILogger<Core.Checkout.Services.BasketCalculationService>>().Object,
            taxProviderManager: _fixture.TaxProviderManagerMock.Object,
            taxService: _fixture.GetService<ITaxService>(),
            taxOrchestrationService: _fixture.GetService<Core.Tax.Services.Interfaces.ITaxOrchestrationService>(),
            storeSettingsService: storeSettingsMock.Object,
            customerService: _customerService);

        var basket = _checkoutService.CreateBasket("USD", "$");
        basket.CustomerId = exemptMember.Id;
        basket.ShippingAddress = dataBuilder.CreateTestAddress(exemptMember.Email, "GB");
        basket.BillingAddress = dataBuilder.CreateTestAddress(exemptMember.Email, "GB");
        basket.LineItems.Add(_checkoutService.CreateLineItem(product, 1));

        await calcService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB",
            ShippingAmountOverride = 0m
        });

        basket.IsTaxExempt.ShouldBeFalse();
        basket.Tax.ShouldBe(20m);
        basket.Total.ShouldBe(120m);
    }

    [Fact]
    public async Task S04_07_SaveShippingSelections_OnDraftLockedBasket_RejectsLocalPickupAndPreservesQuotedShipping()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Zero", 0m);
        var warehouse = dataBuilder.CreateWarehouse("Pickup WH", "GB");
        warehouse.AllowLocalPickup = true;
        dataBuilder.AddServiceRegion(warehouse, "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var productRoot = dataBuilder.CreateProductRoot("Draft Item", taxGroup);
        var product = dataBuilder.CreateProduct("Draft Item", productRoot, price: 100m);
        product.Sku = "SKU-DRAFT-SHIP";
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("USD", "$");
        basket.ShippingAddress = dataBuilder.CreateTestAddress("draft@example.com", "GB");
        basket.BillingAddress = dataBuilder.CreateTestAddress("draft@example.com", "GB");
        basket.SetProtectedExtendedData(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Constants.ExtendedDataKeys.DraftOrderId] = Guid.NewGuid().ToString(),
            [Constants.ExtendedDataKeys.DraftShippingAmount] = "25",
            [Constants.ExtendedDataKeys.DraftPricesLocked] = "true"
        });
        basket.LineItems.Add(_checkoutService.CreateLineItem(product, 1));
        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB",
            ShippingAmountOverride = 0m
        });

        // Quoted draft shipping (25) must win over caller's ShippingAmountOverride (0)
        basket.Shipping.ShouldBe(25m);

        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress
        };

        var pickupResult = await _checkoutService.SaveShippingSelectionsAsync(new SaveShippingSelectionsParameters
        {
            Basket = basket,
            Session = session,
            Selections = new Dictionary<Guid, string>
            {
                [Guid.NewGuid()] = SelectionKeyExtensions.ForLocalPickup(warehouse.Id)
            }
        });

        pickupResult.Success.ShouldBeFalse();
        pickupResult.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("draft order", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task S07_06_OrdersApiController_DeleteOrders_RejectsExceedingMaxBulkBatchSize()
    {
        var invoiceServiceMock = new Mock<IInvoiceService>();
        var controller = new OrdersApiController(
            Mock.Of<IPaymentService>(),
            invoiceServiceMock.Object,
            Mock.Of<IInvoiceEditService>(),
            Mock.Of<ICustomerService>(),
            Mock.Of<IFulfilmentSubmissionService>(),
            Mock.Of<IShipmentService>(),
            Mock.Of<IReportingService>(),
            Mock.Of<IStatementService>(),
            Mock.Of<IProductService>(),
            Mock.Of<IAddressLookupService>(),
            Mock.Of<IOrdersDtoMapper>(),
            Mock.Of<IOrdersRequestMapper>(),
            Mock.Of<IBackOfficeSecurityAccessor>());

        var oversized = new DeleteOrdersDto
        {
            Ids = Enumerable.Range(0, OrdersApiController.MaxBulkBatchSize + 1)
                .Select(_ => Guid.NewGuid())
                .ToList()
        };

        var actionResult = await controller.DeleteOrders(oversized, CancellationToken.None);
        actionResult.ShouldBeOfType<BadRequestObjectResult>();
        invoiceServiceMock.Verify(s => s.SoftDeleteInvoicesAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task S07_06_SoftDeleteInvoicesAsync_ConcurrentWithCancelInvoice_ReleasesReservedStockOnlyOnce()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Zero", 0m);
        var warehouse = dataBuilder.CreateWarehouse("Stock WH", "GB");
        dataBuilder.AddServiceRegion(warehouse, "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var productRoot = dataBuilder.CreateProductRoot("Tracked Item", taxGroup);
        var product = dataBuilder.CreateProduct("Tracked Item", productRoot, price: 20m);
        product.Sku = "SKU-B04-STOCK";
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 20, trackStock: true);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Create two orders reserving 5 units each (total ReservedStock = 10)
        async Task<Invoice> CreateReservedInvoiceAsync(string email)
        {
            var b = _checkoutService.CreateBasket("USD", "$");
            b.BillingAddress = dataBuilder.CreateTestAddress(email, "GB");
            b.ShippingAddress = dataBuilder.CreateTestAddress(email, "GB");
            var li = _checkoutService.CreateLineItem(product, 5);
            await _checkoutService.AddToBasketAsync(b, li, "GB");
            var groups = await _shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
            {
                Basket = b,
                ShippingAddress = b.ShippingAddress
            });
            var grp = groups.WarehouseGroups.ShouldHaveSingleItem();
            var sess = new CheckoutSession
            {
                BasketId = b.Id,
                BillingAddress = b.BillingAddress,
                ShippingAddress = b.ShippingAddress,
                SelectedShippingOptions = new Dictionary<Guid, string>
                {
                    [grp.GroupId] = SelectionKeyExtensions.ForShippingOption(shippingOption.Id)
                }
            };
            var created = await _invoiceService.CreateOrderFromBasketAsync(b, sess, suppressNotifications: true);
            created.Success.ShouldBeTrue();
            return created.ResultObject!;
        }

        var invoice1 = await CreateReservedInvoiceAsync("stock1@example.com");
        var invoice2 = await CreateReservedInvoiceAsync("stock2@example.com");
        invoice2.ShouldNotBeNull();

        // Concurrently cancel AND soft-delete invoice1
        await Task.WhenAll(
            Task.Run(() => _invoiceService.CancelInvoiceAsync(new CancelInvoiceParameters
            {
                InvoiceId = invoice1.Id,
                Reason = "Concurrent cancel"
            })),
            Task.Run(() => _invoiceService.SoftDeleteInvoicesAsync([invoice1.Id])));

        _fixture.DbContext.ChangeTracker.Clear();
        var pw = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);

        // invoice2 still holds its 5 reserved units; invoice1's 5 units must have been released AT MOST ONCE
        pw.ReservedStock.ShouldBe(5);
    }

    [Fact]
    public async Task S07_08_InvoiceEditService_And_PostPurchaseUpsellService_RejectQuantityExceedingMaxLineItemQuantity()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice("qty@example.com", 50m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var overMax = Constants.Basket.MaxLineItemQuantity + 1;

        var editLineResult = await _invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = new EditInvoiceDto
            {
                LineItems = [new EditLineItemDto { Id = Guid.NewGuid(), Quantity = overMax }]
            }
        });
        editLineResult.Success.ShouldBeFalse();
        editLineResult.ErrorMessage.ShouldNotBeNull();
        editLineResult.ErrorMessage.ShouldContain(Constants.Basket.MaxLineItemQuantity.ToString());

        var addProductResult = await _invoiceEditService.PreviewInvoiceEditAsync(invoice.Id, new EditInvoiceDto
        {
            ProductsToAdd = [new AddProductToOrderDto { ProductId = Guid.NewGuid(), WarehouseId = Guid.NewGuid(), Quantity = overMax }]
        });
        addProductResult.ShouldBeNull();

        var addCustomResult = await _invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = new EditInvoiceDto
            {
                CustomItems = [new AddCustomItemDto { Name = "Oversized", Sku = "OV-1", Price = 1m, Quantity = overMax }]
            }
        });
        addCustomResult.Success.ShouldBeFalse();
        addCustomResult.ErrorMessage.ShouldNotBeNull();
        addCustomResult.ErrorMessage.ShouldContain(Constants.Basket.MaxLineItemQuantity.ToString());

        var postPurchaseResult = await _postPurchaseUpsellService.AddToOrderAsync(new AddPostPurchaseUpsellParameters
        {
            InvoiceId = invoice.Id,
            ProductId = Guid.NewGuid(),
            Quantity = overMax,
            UpsellRuleId = Guid.NewGuid(),
            SavedPaymentMethodId = Guid.NewGuid()
        });
        postPurchaseResult.Success.ShouldBeFalse();
    }

    private CheckoutExpressPaymentService CreateExpressService() =>
        new(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            _savedPaymentMethodService,
            _invoiceService,
            _checkoutService,
            _checkoutSessionService,
            _fixture.GetService<IBasketCalculationService>(),
            _customerService,
            _fixture.GetService<IStorefrontContextService>(),
            _currencyService,
            _fixture.GetService<IExchangeRateCache>(),
            new Mock<IMemberManager>().Object,
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<BasketFactory>(),
            _fixture.GetService<LineItemFactory>(),
            CreateGuardService(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            _httpContextAccessor,
            new Mock<ILogger<CheckoutExpressPaymentService>>().Object,
            lineItemService: _fixture.GetService<ILineItemService>());

    private CheckoutPaymentsOrchestrationService CreateOrchestrationService()
    {
        var memberManager = new Mock<IMemberManager>().Object;
        var guardService = CreateGuardService(memberManager);
        var savedService = new CheckoutSavedPaymentService(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            _savedPaymentMethodService,
            _invoiceService,
            _checkoutService,
            _customerService,
            memberManager,
            guardService,
            new Mock<ILogger<CheckoutSavedPaymentService>>().Object);

        return new CheckoutPaymentsOrchestrationService(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            _savedPaymentMethodService,
            _invoiceService,
            _checkoutService,
            _checkoutSessionService,
            _customerService,
            _fixture.GetService<IStorefrontContextService>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            memberManager,
            _httpContextAccessor,
            guardService,
            CreateExpressService(),
            savedService,
            new Mock<ILogger<CheckoutPaymentsOrchestrationService>>().Object,
            checkoutDiscountService: _fixture.GetService<ICheckoutDiscountService>(),
            statementService: _statementService);
    }

    private CheckoutPaymentGuardService CreateGuardService(IMemberManager? memberManager = null) =>
        new(
            _paymentService,
            _checkoutService,
            _checkoutSessionService,
            _customerService,
            _postPurchaseUpsellService,
            new Mock<IMediaService>().Object,
            new MediaUrlGeneratorCollection(() => []),
            memberManager ?? new Mock<IMemberManager>().Object,
            _httpContextAccessor,
            new Mock<ILogger<CheckoutPaymentGuardService>>().Object);

    private async Task<(Basket Basket, CheckoutSession Session)> SeedCheckoutBasketAsync(
        string sku,
        decimal price,
        int stock = 10,
        decimal shippingCost = 5m,
        Core.Customers.Models.Customer? customer = null)
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup($"No Tax-{sku}", 0m);
        var warehouse = dataBuilder.CreateWarehouse($"WH-{sku}", "GB");
        dataBuilder.AddServiceRegion(warehouse, "GB");
        var shippingOption = dataBuilder.CreateShippingOption($"Standard-{sku}", warehouse, fixedCost: shippingCost);
        var productRoot = dataBuilder.CreateProductRoot($"Product-{sku}", taxGroup);
        var product = dataBuilder.CreateProduct($"Product-{sku}", productRoot, price: price);
        product.Sku = sku;
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: stock);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var email = customer?.Email ?? $"{sku.ToLowerInvariant()}@example.com";
        var basket = _checkoutService.CreateBasket("USD", "$");
        basket.CustomerId = customer?.Id;
        basket.BillingAddress = dataBuilder.CreateTestAddress(email, "GB");
        basket.ShippingAddress = dataBuilder.CreateTestAddress(email, "GB");
        var li = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, li, "GB");

        var groups = await _shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
        {
            Basket = basket,
            ShippingAddress = basket.ShippingAddress
        });
        var grp = groups.WarehouseGroups.ShouldHaveSingleItem();

        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB",
            ShippingAmountOverride = shippingCost
        });

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress,
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [grp.GroupId] = SelectionKeyExtensions.ForShippingOption(shippingOption.Id)
            }
        };

        return (basket, session);
    }

    private async Task PersistBasketAndSessionAsync(Basket basket, CheckoutSession session)
    {
        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var httpContext = _fixture.MockHttpContext.HttpContext!;
        httpContext.Items["merchello:Basket"] = basket;
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("store.example.test");
        await _checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = session.BillingAddress,
            Shipping = session.ShippingAddress,
            SameAsBilling = true
        });
        await _checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
        {
            BasketId = basket.Id,
            Selections = session.SelectedShippingOptions
        });
    }
}
