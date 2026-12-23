using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.PayPal;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments;

[Collection("Integration Tests")]
public class AuditBatchB03SavedPaymentAndVaultTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly IInvoiceService _invoiceService;
    private readonly IPaymentService _paymentService;

    public AuditBatchB03SavedPaymentAndVaultTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _checkoutService = _fixture.GetService<ICheckoutService>();
        _invoiceService = _fixture.GetService<IInvoiceService>();
        _paymentService = _fixture.GetService<IPaymentService>();
    }

    [Fact]
    public async Task XB01_PublishDeferredInvoiceNotifications_DeletesSettledMemberBasketFromDatabase()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main WH", "US");
        dataBuilder.AddServiceRegion(warehouse, "US");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = dataBuilder.CreateTaxGroup("Zero Tax", 0m);
        var root = dataBuilder.CreateProductRoot("Member Hoodie", taxGroup);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        var product = dataBuilder.CreateProduct("Member Hoodie", root, price: 80m);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 50);

        var memberKey = Guid.NewGuid();
        var customer = dataBuilder.CreateCustomer("member-basket@example.com", "Member", "Buyer");
        customer.MemberKey = memberKey;
        await dataBuilder.SaveChangesAsync();

        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasket(new AddToBasketParameters
        {
            ItemToAdd = lineItem,
            CustomerId = customer.Id
        });

        var basket = await _checkoutService.GetBasket(new GetBasketParameters { CustomerId = customer.Id });
        basket.ShouldNotBeNull();
        var basketId = basket.Id;

        var session = new CheckoutSession
        {
            BasketId = basketId,
            BillingAddress = CreateUsAddress("member-basket@example.com"),
            ShippingAddress = CreateUsAddress("member-basket@example.com"),
            SelectedShippingOptions = new Dictionary<Guid, string> { [warehouse.Id] = $"so:{shippingOption.Id}" }
        };

        var createResult = await _invoiceService.CreateOrderFromBasketAsync(
            basket,
            session,
            suppressNotifications: true);
        createResult.Success.ShouldBeTrue();
        var invoice = createResult.ResultObject!;

        // Basket still exists before settlement
        var beforeSettle = await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId });
        beforeSettle.ShouldNotBeNull();

        // Settlement publishes deferred notifications and must delete the settled DB basket row
        await _invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id);

        _fixture.DbContext.ChangeTracker.Clear();
        var afterSettle = await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId });
        afterSettle.ShouldBeNull();

        _fixture.MockHttpContext.HttpContext!.Items.Clear();
        var memberBasketAfterSettle = await _checkoutService.GetBasket(new GetBasketParameters { CustomerId = customer.Id });
        memberBasketAfterSettle.ShouldBeNull();
    }

    [Fact]
    public async Task XB01_ProcessSavedPaymentAsync_TimeoutRetryOnAlreadySettledBasket_DoesNotMintSecondInvoiceOrDoubleCharge()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var memberKey = Guid.NewGuid();
        var customer = dataBuilder.CreateCustomer("double-charge@example.com", "Repeat", "Buyer");
        customer.MemberKey = memberKey;
        var basket = dataBuilder.CreateBasket(customer.Id);
        basket.LineItems = [new LineItem { Name = "Widget", Sku = "WID-1", Quantity = 1, Amount = 50m, LineItemType = LineItemType.Product }];
        var existingPaidInvoice = dataBuilder.CreateInvoice(customer.Email, total: 50m, customer: customer);
        existingPaidInvoice.BasketId = basket.Id;
        var paidPayment = dataBuilder.CreatePayment(existingPaidInvoice, 50m, "USD", "stripe");
        paidPayment.PaymentProviderAlias = "stripe";
        paidPayment.TransactionId = "pi_paid_once";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var savedMethod = new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            ProviderAlias = "stripe",
            MethodType = SavedPaymentMethodType.Card,
            ProviderMethodId = "pm_test_repeat",
            DisplayLabel = "Visa 4242",
            ExpiryMonth = 12,
            ExpiryYear = DateTime.UtcNow.Year + 2
        };

        var memberIdentity = new MemberIdentityUser(1) { Key = memberKey, Email = customer.Email, UserName = customer.Email };
        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(memberIdentity);

        var savedMethodServiceMock = new Mock<ISavedPaymentMethodService>();
        savedMethodServiceMock
            .Setup(s => s.GetPaymentMethodAsync(savedMethod.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(savedMethod);

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsVaultedPayments = true
        });
        providerMock.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "cards",
                DisplayName = "Cards",
                MethodType = PaymentMethodTypes.Cards,
                IntegrationType = PaymentIntegrationType.DirectForm
            }
        ]);
        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(pm => pm.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                providerMock.Object,
                new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true, IsVaultingEnabled = true }));

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);

        var guardService = new CheckoutPaymentGuardService(
            _paymentService,
            _checkoutService,
            _fixture.GetService<ICheckoutSessionService>(),
            _fixture.GetService<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            memberManagerMock.Object,
            _fixture.GetService<IHttpContextAccessor>(),
            Mock.Of<ILogger<CheckoutPaymentGuardService>>(),
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>());

        var service = new CheckoutSavedPaymentService(
            providerManagerMock.Object,
            _paymentService,
            savedMethodServiceMock.Object,
            _invoiceService,
            checkoutServiceMock.Object,
            _fixture.GetService<ICustomerService>(),
            memberManagerMock.Object,
            guardService,
            Mock.Of<ILogger<CheckoutSavedPaymentService>>());

        // Simulate timeout retry with InvoiceId = null and a brand new IdempotencyKey
        var retryResult = await service.ProcessSavedPaymentAsync(new ProcessSavedPaymentMethodDto
        {
            InvoiceId = null,
            SavedPaymentMethodId = savedMethod.Id,
            IdempotencyKey = "saved-brand-new-key"
        });

        retryResult.StatusCode.ShouldBe(StatusCodes.Status200OK);
        var dto = retryResult.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        dto.Success.ShouldBeTrue();
        dto.InvoiceId.ShouldBe(existingPaidInvoice.Id);

        // Must NEVER call ChargeAsync a second time or create a second invoice!
        savedMethodServiceMock.Verify(
            s => s.ChargeAsync(It.IsAny<ChargeSavedMethodParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);

        var invoiceCountForBasket = await _fixture.DbContext.Invoices
            .AsNoTracking()
            .CountAsync(i => i.BasketId == basket.Id);
        invoiceCountForBasket.ShouldBe(1);
    }

    [Fact]
    public async Task S05_01_PayPalVault_BindsMerchantCustomerIdAndRejectsMismatchedCustomerConfirmation()
    {
        var customerA = Guid.NewGuid();
        var customerB = Guid.NewGuid();
        string? capturedSetupBody = null;
        var paymentTokensPostCount = 0;

        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_vault_bind","expires_in":3600}""");
            }

            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath.EndsWith("/v3/vault/setup-tokens", StringComparison.Ordinal))
            {
                capturedSetupBody = body;
                return JsonResponse(HttpStatusCode.Created, """
                    {
                        "id": "SETUP-TOKEN-OWNED-BY-A",
                        "links": [{ "rel": "approve", "href": "https://www.sandbox.paypal.com/agreements/approve?approval_token_id=SETUP-TOKEN-OWNED-BY-A" }]
                    }
                    """);
            }

            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath.EndsWith("/v3/vault/setup-tokens/SETUP-TOKEN-OWNED-BY-A", StringComparison.Ordinal))
            {
                var ownerMerchantId = PayPalPaymentProvider.BuildMerchantCustomerId(customerA);
                return JsonResponse(HttpStatusCode.OK, $$"""
                    {
                        "id": "SETUP-TOKEN-OWNED-BY-A",
                        "customer": { "merchant_customer_id": "{{ownerMerchantId}}" }
                    }
                    """);
            }

            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath.EndsWith("/v3/vault/setup-tokens/SETUP-TOKEN-NO-CUSTOMER", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"id":"SETUP-TOKEN-NO-CUSTOMER"}""");
            }

            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath.EndsWith("/v3/vault/payment-tokens", StringComparison.Ordinal))
            {
                paymentTokensPostCount++;
                return JsonResponse(HttpStatusCode.Created, """
                    {
                        "id": "VAULT-TOKEN-123",
                        "customer": { "id": "PAYPAL-CUST-1" },
                        "payment_source": { "paypal": { "email_address": "a@example.com" } }
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler, disposeHandler: false));

        var provider = new PayPalPaymentProvider(factoryMock.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["clientId"] = "client_1",
            ["clientSecret"] = "secret_1",
            ["webhookId"] = "wh_1"
        }, isTestMode: true));

        // 1. Setup token creation includes customer.merchant_customer_id (<= 22 chars)
        var setupResult = await provider.CreateVaultSetupSessionAsync(new VaultSetupRequest
        {
            CustomerId = customerA,
            CustomerEmail = "a@example.com",
            ReturnUrl = "https://shop.example.com/return",
            CancelUrl = "https://shop.example.com/cancel"
        });
        setupResult.Success.ShouldBeTrue();
        capturedSetupBody.ShouldNotBeNullOrWhiteSpace();
        using (var setupDoc = JsonDocument.Parse(capturedSetupBody!))
        {
            var sentMerchantId = setupDoc.RootElement.GetProperty("customer").GetProperty("merchant_customer_id").GetString();
            sentMerchantId.ShouldBe(PayPalPaymentProvider.BuildMerchantCustomerId(customerA));
            sentMerchantId!.Length.ShouldBeLessThanOrEqualTo(22);
        }

        // 2. Customer B attempting to confirm Customer A's setup token must fail closed BEFORE /v3/vault/payment-tokens
        var hijackAttempt = await provider.ConfirmVaultSetupAsync(new VaultConfirmRequest
        {
            CustomerId = customerB,
            SetupSessionId = "SETUP-TOKEN-OWNED-BY-A"
        });
        hijackAttempt.Success.ShouldBeFalse();
        paymentTokensPostCount.ShouldBe(0);

        // 3. Missing merchant_customer_id or Guid.Empty must also fail closed
        var missingOwner = await provider.ConfirmVaultSetupAsync(new VaultConfirmRequest
        {
            CustomerId = customerA,
            SetupSessionId = "SETUP-TOKEN-NO-CUSTOMER"
        });
        missingOwner.Success.ShouldBeFalse();

        var emptyCustomer = await provider.ConfirmVaultSetupAsync(new VaultConfirmRequest
        {
            CustomerId = Guid.Empty,
            SetupSessionId = "SETUP-TOKEN-OWNED-BY-A"
        });
        emptyCustomer.Success.ShouldBeFalse();
        paymentTokensPostCount.ShouldBe(0);

        // 4. Legitimate owner Customer A confirms successfully
        var validConfirm = await provider.ConfirmVaultSetupAsync(new VaultConfirmRequest
        {
            CustomerId = customerA,
            SetupSessionId = "SETUP-TOKEN-OWNED-BY-A"
        });
        validConfirm.Success.ShouldBeTrue();
        validConfirm.ProviderMethodId.ShouldBe("VAULT-TOKEN-123");
        paymentTokensPostCount.ShouldBe(1);
    }

    [Fact]
    public async Task S05_01_SavedPaymentMethodService_BlocksCrossCustomerVaultSetupSessionConfirmation()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customerA = dataBuilder.CreateCustomer("vault-a@example.com", "Alice", "Owner");
        var customerB = dataBuilder.CreateCustomer("vault-b@example.com", "Bob", "Attacker");
        await dataBuilder.SaveChangesAsync();

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "paypal",
            DisplayName = "PayPal",
            SupportsVaultedPayments = true
        });
        providerMock
            .Setup(p => p.CreateVaultSetupSessionAsync(It.IsAny<VaultSetupRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VaultSetupResult
            {
                Success = true,
                SetupSessionId = "SETUP-BINDING-TEST-01",
                RedirectUrl = "https://paypal.example/approve"
            });

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("paypal", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                providerMock.Object,
                new PaymentProviderSetting { ProviderAlias = "paypal", IsEnabled = true, IsVaultingEnabled = true }));

        var service = new SavedPaymentMethodService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providerManagerMock.Object,
            _fixture.GetService<ICustomerService>(),
            new SavedPaymentMethodFactory(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            NullLogger<SavedPaymentMethodService>.Instance,
            _paymentService);

        var create = await service.CreateSetupSessionAsync(new CreateVaultSetupParameters
        {
            CustomerId = customerA.Id,
            ProviderAlias = "paypal",
            ReturnUrl = "https://shop.example/ret",
            CancelUrl = "https://shop.example/can"
        });
        create.Success.ShouldBeTrue();

        var hijack = await service.ConfirmSetupAsync(new ConfirmVaultSetupParameters
        {
            CustomerId = customerB.Id,
            ProviderAlias = "paypal",
            SetupSessionId = "SETUP-BINDING-TEST-01"
        });
        hijack.Success.ShouldBeFalse();
        providerMock.Verify(
            p => p.ConfirmVaultSetupAsync(It.IsAny<VaultConfirmRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task S05_03_SavedPaymentMethodService_ChargeAsync_AcceptsAndRecordsAuthorizedStatus()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("manual-cap@example.com", "Manual", "Capture");
        var invoice = dataBuilder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        var savedMethod = dataBuilder.CreateSavedPaymentMethod(customer, providerAlias: "stripe", displayLabel: "Visa 4242");
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsVaultedPayments = true
        });
        providerMock
            .Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentResult.Authorized("pi_auth_vault_b03", 100m));

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                providerMock.Object,
                new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true, IsVaultingEnabled = true }));

        var service = new SavedPaymentMethodService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providerManagerMock.Object,
            _fixture.GetService<ICustomerService>(),
            new SavedPaymentMethodFactory(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            NullLogger<SavedPaymentMethodService>.Instance,
            _paymentService);

        CrudResult<Payment>? recordedPayment = null;
        var chargeResult = await service.ChargeAsync(new ChargeSavedMethodParameters
        {
            SavedPaymentMethodId = savedMethod.Id,
            InvoiceId = invoice.Id,
            Amount = 100m,
            IdempotencyKey = "idem-auth-b03",
            RecordPaymentInsideLock = true,
            OnPaymentRecorded = r => recordedPayment = r
        });

        chargeResult.Success.ShouldBeTrue();
        chargeResult.ResultObject.ShouldNotBeNull();
        chargeResult.ResultObject!.Status.ShouldBe(PaymentResultStatus.Authorized);
        recordedPayment.ShouldNotBeNull();
        recordedPayment!.Success.ShouldBeTrue();
        recordedPayment.ResultObject.ShouldNotBeNull();
        recordedPayment.ResultObject!.CaptureStatus.ShouldBe(PaymentCaptureStatus.Authorized);

        var persistedPayments = (await _paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        persistedPayments.Count.ShouldBe(1);
        persistedPayments[0].TransactionId.ShouldBe("pi_auth_vault_b03");
        persistedPayments[0].CaptureStatus.ShouldBe(PaymentCaptureStatus.Authorized);
    }

    [Fact]
    public async Task GetProviderMethods_LeavesOutHiddenExpressMethods()
    {
        var setting = new PaymentProviderSetting { Id = Guid.NewGuid(), ProviderAlias = "stripe", DisplayName = "Stripe" };
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "stripe", DisplayName = "Stripe" });
        providerMock.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition { Alias = "applepay", DisplayName = "Apple Pay", IntegrationType = PaymentIntegrationType.Widget, IsExpressCheckout = true },
            new PaymentMethodDefinition { Alias = "klarna", DisplayName = "Klarna", IntegrationType = PaymentIntegrationType.Widget, IsExpressCheckout = true, ShowInCheckoutByDefault = false },
            new PaymentMethodDefinition { Alias = "paybybank", DisplayName = "Pay by Bank", IntegrationType = PaymentIntegrationType.Redirect, ShowInCheckoutByDefault = false }
        ]);
        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock.Setup(m => m.GetProviderSettingAsync(setting.Id, It.IsAny<CancellationToken>())).ReturnsAsync(setting);
        providerManagerMock
            .Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, setting));
        providerManagerMock.Setup(m => m.GetMethodSettingsAsync(setting.Id, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var controller = new PaymentProvidersApiController(
            providerManagerMock.Object,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []));

        var response = await controller.GetProviderMethods(setting.Id);

        response.ShouldBeOfType<OkObjectResult>().Value
            .ShouldBeAssignableTo<IEnumerable<PaymentMethodSettingDto>>()!
            .Select(m => m.MethodAlias)
            .ShouldBe(["applepay", "paybybank"]);
    }

    [Fact]
    public async Task S05_04_PaymentProvidersApiController_AllEightTestEndpoints_BlockLiveModeWithZeroGatewayCalls()
    {
        var settingId = Guid.NewGuid();
        var liveSetting = new PaymentProviderSetting
        {
            Id = settingId,
            ProviderAlias = "stripe",
            DisplayName = "Stripe Live",
            IsEnabled = true,
            IsTestMode = false,
            IsVaultingEnabled = true
        };

        var providerMock = new Mock<IPaymentProvider>(MockBehavior.Strict);
        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderSettingAsync(settingId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(liveSetting);

        var controller = new PaymentProvidersApiController(
            providerManagerMock.Object,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var r1 = await controller.TestProvider(settingId, new TestPaymentProviderDto { Amount = 10m });
        var r2 = await controller.ProcessTestPayment(settingId, new ProcessTestPaymentDto { Amount = 10m, MethodAlias = "cards" });
        var r3 = await controller.SimulateWebhook(settingId, new SimulateWebhookDto { EventType = "payment.succeeded", Amount = 10m });
        var r4 = await controller.TestPaymentLink(settingId, new TestPaymentLinkRequestDto { Amount = 10m });
        var r5 = await controller.TestVaultSetup(settingId);
        var r6 = await controller.TestVaultConfirm(settingId, new TestVaultConfirmRequestDto { SetupSessionId = "seti_123" });
        var r7 = await controller.TestVaultCharge(settingId, new TestVaultChargeRequestDto { ProviderMethodId = "pm_123", Amount = 10m });
        var r8 = await controller.TestVaultDelete(settingId, "pm_123", "cus_123");
        var r9 = await controller.GetTestExpressConfig(settingId, "paypal", 10m);

        IActionResult[] allResults = [r1, r2, r3, r4, r5, r6, r7, r8, r9];
        foreach (var result in allResults)
        {
            result.ShouldBeOfType<BadRequestObjectResult>();
        }

        // Strict mock + providerManager GetProviderAsync never called proves zero gateway side effects
        providerManagerMock.Verify(
            m => m.GetProviderAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static Address CreateUsAddress(string email) => new()
    {
        Name = "Test Buyer",
        Email = email,
        AddressOne = "123 Market St",
        TownCity = "Austin",
        CountyState = new CountyState { Name = "Texas", RegionCode = "TX" },
        PostalCode = "78701",
        Country = "United States",
        CountryCode = "US"
    };

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            return responder(request, body);
        }
    }
}
