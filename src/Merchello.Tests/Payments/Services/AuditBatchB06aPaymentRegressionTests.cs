using Merchello.Controllers;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments.Services;

[Collection("Integration Tests")]
public class AuditBatchB06aPaymentRegressionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IPaymentService _paymentService;

    public AuditBatchB06aPaymentRegressionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _paymentService = fixture.GetService<IPaymentService>();
    }

    [Fact]
    public async Task S02_02_PaymentLinkServiceAndController_EnforceStoreScope_AcrossCreateGetAndDeactivate()
    {
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();

        var dataBuilder = _fixture.CreateDataBuilder();
        var invoiceB = dataBuilder.CreateInvoice(total: 120m);
        invoiceB.StoreId = storeBId;
        invoiceB.ExtendedData["PaymentLink:Url"] = "https://pay.stripe.com/store-b-link";
        invoiceB.ExtendedData["PaymentLink:ProviderId"] = "plink_store_b";
        invoiceB.ExtendedData["PaymentLink:ProviderAlias"] = "stripe";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeContext = new StoreContext(new HttpContextAccessor());
        var pmMock = new Mock<IPaymentProviderManager>(MockBehavior.Strict);
        var linkService = new PaymentLinkService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            pmMock.Object,
            _paymentService,
            NullLogger<PaymentLinkService>.Instance,
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            storeContext,
            _fixture.GetService<IOptions<MerchelloSettings>>());

        using (storeContext.BeginScope(storeAId, "store-a", isDefaultStore: false))
        {
            var createResult = await linkService.CreatePaymentLinkAsync(invoiceB.Id, "stripe", "admin");
            createResult.Success.ShouldBeFalse();
            createResult.Messages.ShouldContain(m => m.Message!.Contains("Invoice not found"));

            var linkInfo = await linkService.GetPaymentLinkForInvoiceAsync(invoiceB.Id);
            linkInfo.ShouldBeNull();

            var deactivateResult = await linkService.DeactivatePaymentLinkAsync(invoiceB.Id);
            deactivateResult.Success.ShouldBeFalse();
            deactivateResult.Messages.ShouldContain(m => m.Message!.Contains("Invoice not found"));

            // Controller-level store scope guard returns 404 before calling PaymentLinkService
            var linkServiceMock = new Mock<IPaymentLinkService>(MockBehavior.Strict);
            var invoiceServiceMock = new Mock<IInvoiceService>();
            invoiceServiceMock
                .Setup(x => x.GetInvoiceAsync(invoiceB.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(invoiceB);
            var securityAccessor = new Mock<IBackOfficeSecurityAccessor>();
            var controller = new PaymentLinksApiController(
                linkServiceMock.Object,
                securityAccessor.Object,
                invoiceServiceMock.Object,
                storeContext);

            (await controller.CreatePaymentLink(new CreatePaymentLinkDto { InvoiceId = invoiceB.Id, ProviderAlias = "stripe" }))
                .ShouldBeOfType<NotFoundObjectResult>();
            (await controller.GetPaymentLink(invoiceB.Id))
                .ShouldBeOfType<NotFoundObjectResult>();
            (await controller.DeactivatePaymentLink(invoiceB.Id))
                .ShouldBeOfType<NotFoundObjectResult>();
        }

        // Provider manager was never invoked for out-of-scope Store B invoice
        pmMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task XB_01_PaymentService_EntersInvoiceStoreScope_BeforeResolvingProvider_UnderAllStoresScope()
    {
        var storeA = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "default", IsDefault = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", IsDefault = false };

        var dataBuilder = _fixture.CreateDataBuilder();
        // Owes enough for the capture below, next to the payment of 100
        var invoiceB = dataBuilder.CreateInvoice(total: 240m);
        invoiceB.StoreId = storeB.Id;
        var capturedPayment = dataBuilder.CreatePayment(invoiceB, amount: 100m);
        capturedPayment.PaymentProviderAlias = "stripe";
        capturedPayment.TransactionId = $"ch_{Guid.NewGuid():N}";
        capturedPayment.CaptureStatus = PaymentCaptureStatus.Captured;

        var authorizedPayment = dataBuilder.CreatePayment(invoiceB, amount: 80m);
        authorizedPayment.PaymentProviderAlias = "stripe";
        authorizedPayment.TransactionId = $"pi_{Guid.NewGuid():N}";
        authorizedPayment.CaptureStatus = PaymentCaptureStatus.Authorized;
        authorizedPayment.AuthorizedAmount = 80m;

        var voidablePayment = dataBuilder.CreatePayment(invoiceB, amount: 60m);
        voidablePayment.PaymentProviderAlias = "stripe";
        voidablePayment.TransactionId = $"pi_{Guid.NewGuid():N}";
        voidablePayment.CaptureStatus = PaymentCaptureStatus.Authorized;
        voidablePayment.AuthorizedAmount = 60m;

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeContext = new StoreContext(new HttpContextAccessor());
        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeB.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeB);
        multiStoreMock.Setup(m => m.GetDefaultStoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(storeA);

        var observedStoreScopes = new List<(Guid StoreId, string? StoreKey, bool IsAllStores, bool IsDefault)>();
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe Store B",
            SupportsRefunds = true,
            SupportsPartialRefunds = true,
            SupportsAuthAndCapture = true
        });
        providerMock
            .Setup(p => p.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(RefundResult.Successful($"re_{Guid.NewGuid():N}", 25m));
        providerMock
            .Setup(p => p.CapturePaymentAsync(It.IsAny<string>(), It.IsAny<decimal?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentCaptureResult.Successful($"cap_{Guid.NewGuid():N}", 80m));
        providerMock
            .Setup(p => p.VoidPaymentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentVoidResult.Successful($"void_{Guid.NewGuid():N}"));

        var registered = new RegisteredPaymentProvider(
            providerMock.Object,
            new PaymentProviderSetting { ProviderAlias = "stripe", DisplayName = "Stripe Store B", IsEnabled = true });

        var pmMock = new Mock<IPaymentProviderManager>();
        pmMock
            .Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .Callback(() => observedStoreScopes.Add((
                storeContext.CurrentStoreId,
                storeContext.CurrentStoreKey,
                storeContext.IsAllStoresScope,
                storeContext.IsDefaultStore)))
            .ReturnsAsync(registered);

        var paymentService = new PaymentService(
            pmMock.Object,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<PaymentFactory>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IRateLimiter>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<PaymentService>.Instance,
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            storeContext,
            refundAuthorizationService: null,
            multiStoreService: multiStoreMock.Object);

        using (storeContext.BeginAllStoresScope())
        {
            var refundRes = await paymentService.ProcessRefundAsync(new ProcessRefundParameters
            {
                PaymentId = capturedPayment.Id,
                Amount = 25m,
                Reason = "Store B refund"
            });
            refundRes.Success.ShouldBeTrue();

            var captureRes = await paymentService.CapturePaymentAsync(new CapturePaymentParameters
            {
                PaymentId = authorizedPayment.Id,
                Amount = 80m
            });
            captureRes.Success.ShouldBeTrue();

            var voidRes = await paymentService.VoidAuthorizationAsync(new VoidPaymentParameters
            {
                PaymentId = voidablePayment.Id,
                Reason = "Store B void"
            });
            voidRes.Success.ShouldBeTrue();
        }

        observedStoreScopes.Count.ShouldBe(3);
        foreach (var observed in observedStoreScopes)
        {
            observed.StoreId.ShouldBe(storeB.Id);
            observed.StoreKey.ShouldBe("store-b");
            observed.IsAllStores.ShouldBeFalse();
            observed.IsDefault.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task XB_01_PaymentLinkService_EntersInvoiceStoreScope_ForCreateAndDeactivate_UnderAllStoresScope()
    {
        var storeA = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "default", IsDefault = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", IsDefault = false };

        var dataBuilder = _fixture.CreateDataBuilder();
        var invoiceB = dataBuilder.CreateInvoice(total: 90m);
        invoiceB.StoreId = storeB.Id;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeContext = new StoreContext(new HttpContextAccessor());
        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeB.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeB);
        multiStoreMock.Setup(m => m.GetDefaultStoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(storeA);

        var observedScopes = new List<(Guid StoreId, string? StoreKey, bool IsAllStores)>();
        PaymentLinkRequest? capturedRequest = null;

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe Store B",
            SupportsPaymentLinks = true
        });
        providerMock
            .Setup(p => p.CreatePaymentLinkAsync(It.IsAny<PaymentLinkRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PaymentLinkRequest, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync(new PaymentLinkResult
            {
                Success = true,
                PaymentUrl = "https://pay.stripe.com/store-b-new",
                ProviderLinkId = "plink_store_b_new"
            });
        providerMock
            .Setup(p => p.DeactivatePaymentLinkAsync("plink_store_b_new", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var registered = new RegisteredPaymentProvider(
            providerMock.Object,
            new PaymentProviderSetting { ProviderAlias = "stripe", DisplayName = "Stripe Store B", IsEnabled = true });

        var pmMock = new Mock<IPaymentProviderManager>();
        pmMock
            .Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => observedScopes.Add((storeContext.CurrentStoreId, storeContext.CurrentStoreKey, storeContext.IsAllStoresScope)))
            .ReturnsAsync(registered);

        var merchelloOptions = _fixture.GetService<IOptions<MerchelloSettings>>().Value;
        var originalWebsiteUrl = merchelloOptions.Store.WebsiteUrl;
        merchelloOptions.Store.WebsiteUrl = "https://store-b.example.com";
        try
        {
            var linkService = new PaymentLinkService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                pmMock.Object,
                _paymentService,
                NullLogger<PaymentLinkService>.Instance,
                _fixture.GetService<IMerchelloStoreSettingsService>(),
                storeContext,
                _fixture.GetService<IOptions<MerchelloSettings>>(),
                multiStoreMock.Object);

            using (storeContext.BeginAllStoresScope())
            {
                var createResult = await linkService.CreatePaymentLinkAsync(invoiceB.Id, "stripe", "admin");
                createResult.Success.ShouldBeTrue();

                var deactivateResult = await linkService.DeactivatePaymentLinkAsync(invoiceB.Id);
                deactivateResult.Success.ShouldBeTrue();
            }

            observedScopes.Count.ShouldBe(2);
            observedScopes.ShouldAllBe(s => s.StoreId == storeB.Id && s.StoreKey == "store-b" && !s.IsAllStores);
            capturedRequest.ShouldNotBeNull();
            capturedRequest!.WebhookUrl.ShouldNotBeNull();
            capturedRequest.WebhookUrl!.ShouldEndWith("/store-b");
        }
        finally
        {
            merchelloOptions.Store.WebsiteUrl = originalWebsiteUrl;
        }
    }

    [Fact]
    public async Task S05_04_CreatePaymentLinkAsync_DeactivatesProviderLinkAndAborts_WhenInvoicePaidDuringProviderCall()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var deactivatedLinkIds = new List<string>();
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsPaymentLinks = true
        });
        providerMock
            .Setup(p => p.CreatePaymentLinkAsync(It.IsAny<PaymentLinkRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                // Simulate an out-of-band settlement committing while the external provider HTTP request is in flight
                await using var db = _fixture.CreateDbContext();
                var paymentFactory = _fixture.GetService<PaymentFactory>();
                var payment = paymentFactory.CreateManualPayment(
                    invoiceId: invoice.Id,
                    amount: 100m,
                    currencyCode: invoice.CurrencyCode,
                    storeCurrencyCode: invoice.StoreCurrencyCode,
                    pricingExchangeRate: invoice.PricingExchangeRate,
                    paymentMethod: "cash",
                    description: "Concurrent settlement");
                db.Payments.Add(payment);
                await db.SaveChangesAsync();

                return new PaymentLinkResult
                {
                    Success = true,
                    PaymentUrl = "https://pay.stripe.com/orphaned_link",
                    ProviderLinkId = "plink_orphaned"
                };
            });
        providerMock
            .Setup(p => p.DeactivatePaymentLinkAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((id, _) => deactivatedLinkIds.Add(id))
            .ReturnsAsync(true);

        var registered = new RegisteredPaymentProvider(
            providerMock.Object,
            new PaymentProviderSetting { ProviderAlias = "stripe", DisplayName = "Stripe", IsEnabled = true });
        var pmMock = new Mock<IPaymentProviderManager>();
        pmMock.Setup(m => m.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>())).ReturnsAsync(registered);

        var linkService = new PaymentLinkService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            pmMock.Object,
            _paymentService,
            NullLogger<PaymentLinkService>.Instance);

        var result = await linkService.CreatePaymentLinkAsync(invoice.Id, "stripe", "admin");

        result.Success.ShouldBeFalse();
        result.Messages.ShouldContain(m => m.Message!.Contains("paid", StringComparison.OrdinalIgnoreCase));
        deactivatedLinkIds.ShouldContain("plink_orphaned");

        await using var verifyDb = _fixture.CreateDbContext();
        var reloaded = await verifyDb.Invoices.AsNoTracking().FirstAsync(x => x.Id == invoice.Id);
        reloaded.ExtendedData.ContainsKey("PaymentLink:Url").ShouldBeFalse();
    }

    [Fact]
    public async Task S05_03_BatchMarkAsPaidAsync_SerializesConcurrentCalls_WithoutDoublePayment()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var tasks = Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            _paymentService.BatchMarkAsPaidAsync(new BatchMarkAsPaidParameters
            {
                InvoiceIds = [invoice.Id],
                PaymentMethod = "bank_transfer",
                Reference = "BATCH-RACE"
            })));

        var results = await Task.WhenAll(tasks);

        results.Count(r => r.Success && r.ResultObject?.Count == 1).ShouldBe(1);

        var payments = (await _paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        payments.Count.ShouldBe(1);
        payments.Sum(p => p.Amount).ShouldBe(100m);
    }

    [Fact]
    public async Task S05_02_SavedPaymentMethodService_ReleasesProcessingMarkerAndFails_WhenRecordPaymentInsideLockFails()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer();
        var savedMethod = dataBuilder.CreateSavedPaymentMethod(customer, providerAlias: "stripe");
        var invoice = dataBuilder.CreateInvoice(total: 50m, customer: customer);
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
            .ReturnsAsync(PaymentResult.Completed($"ch_{Guid.NewGuid():N}", 50m));

        var pmMock = new Mock<IPaymentProviderManager>();
        pmMock.Setup(m => m.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                providerMock.Object,
                new PaymentProviderSetting
                {
                    ProviderAlias = "stripe",
                    DisplayName = "Stripe",
                    IsEnabled = true,
                    IsVaultingEnabled = true
                }));

        var failingPaymentService = new Mock<IPaymentService>();
        failingPaymentService
            .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns((CalculatePaymentStatusParameters p) => _paymentService.CalculatePaymentStatus(p));
        failingPaymentService
            .Setup(p => p.RecordPaymentAsync(It.IsAny<RecordPaymentParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var failed = new CrudResult<Payment>();
                failed.AddErrorMessage("Simulated payment record failure.");
                return failed;
            });

        var idempotencyService = _fixture.GetService<IPaymentIdempotencyService>();
        var savedService = new SavedPaymentMethodService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            pmMock.Object,
            _fixture.GetService<ICustomerService>(),
            new SavedPaymentMethodFactory(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            idempotencyService,
            NullLogger<SavedPaymentMethodService>.Instance,
            paymentService: failingPaymentService.Object);

        var idempotencyKey = $"saved-record-fail-{Guid.NewGuid():N}";
        var result = await savedService.ChargeAsync(new ChargeSavedMethodParameters
        {
            InvoiceId = invoice.Id,
            SavedPaymentMethodId = savedMethod.Id,
            Amount = 50m,
            IdempotencyKey = idempotencyKey,
            RecordPaymentInsideLock = true
        });

        result.Success.ShouldBeFalse();
        result.Messages.ShouldContain(m => m.Message!.Contains("Simulated payment record failure."));

        // Processing marker MUST have been cleared (not stuck for 5 minutes)
        (await idempotencyService.TryMarkAsProcessingAsync(idempotencyKey)).ShouldBeTrue();
        idempotencyService.ClearProcessingMarker(idempotencyKey);
    }

    [Fact]
    public async Task S05_02_PostPurchaseUpsellService_GeneratesDistinctIdempotencyKeys_WhenSwitchingSavedCard()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse();
        var productRoot = dataBuilder.CreateProductRoot("Upsell Tee");
        var product = dataBuilder.CreateProduct("Upsell Tee M", productRoot, price: 20m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);
        var customer = dataBuilder.CreateCustomer();
        var invoice = dataBuilder.CreateInvoice(total: 100m, customer: customer);
        invoice.ShippingAddress.CountryCode = "GB";
        invoice.ExtendedData["PostPurchaseEligible"] = true;
        invoice.ExtendedData["PostPurchaseWindowEndsUtc"] = DateTime.UtcNow.AddMinutes(10).ToString("O");
        var order = dataBuilder.CreateOrder(invoice, warehouse, _fixture.GetService<IShippingOptionService>() != null
            ? dataBuilder.CreateShippingOption("Standard", warehouse)
            : null!);
        dataBuilder.CreateLineItem(order, product, quantity: 1, amount: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var methodAId = Guid.NewGuid();
        var methodBId = Guid.NewGuid();
        var capturedKeys = new List<string>();

        var savedMethodMock = new Mock<ISavedPaymentMethodService>();
        savedMethodMock
            .Setup(x => x.GetPaymentMethodAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => new SavedPaymentMethod
            {
                Id = id,
                CustomerId = customer.Id,
                ProviderAlias = "stripe",
                ProviderMethodId = $"pm_{id:N}",
                ProviderCustomerId = "cus_123",
                MethodType = SavedPaymentMethodType.Card,
                DisplayLabel = "Card"
            });
        savedMethodMock
            .Setup(x => x.ChargeAsync(It.IsAny<ChargeSavedMethodParameters>(), It.IsAny<CancellationToken>()))
            .Callback<ChargeSavedMethodParameters, CancellationToken>((p, _) => capturedKeys.Add(p.IdempotencyKey ?? string.Empty))
            .ReturnsAsync(() =>
            {
                var failed = new CrudResult<PaymentResult>();
                failed.AddErrorMessage("Card declined");
                return failed;
            });

        var shippingMock = new Mock<IShippingService>();
        shippingMock
            .Setup(x => x.GetFulfillmentOptionsForProductAsync(product.Id, "GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductFulfillmentOptionsDto
            {
                CanAddToOrder = true,
                FulfillingWarehouse = new FulfillmentWarehouseDto { Id = warehouse.Id, Name = warehouse.Name ?? "Main" }
            });

        var invoiceEditMock = new Mock<IInvoiceEditService>();
        invoiceEditMock
            .Setup(x => x.PreviewInvoiceEditAsync(invoice.Id, It.IsAny<EditInvoiceDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PreviewEditResultDto
            {
                Total = 120m,
                SubTotal = 120m,
                DiscountTotal = 0m,
                Warnings = []
            });

        var ruleId = Guid.NewGuid();
        var upsellEngineMock = new Mock<IUpsellEngine>();
        upsellEngineMock
            .Setup(x => x.GetSuggestionsForLocationAsync(
                It.IsAny<UpsellContext>(),
                UpsellDisplayLocation.Confirmation,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new UpsellSuggestion
                {
                    UpsellRuleId = ruleId,
                    Heading = "Add tee",
                    CheckoutMode = CheckoutUpsellMode.PostPurchase,
                    Products =
                    [
                        new UpsellProduct
                        {
                            ProductId = product.Id,
                            ProductRootId = productRoot.Id,
                            Name = product.Name ?? "Upsell Tee M",
                            Price = 20m
                        }
                    ]
                }
            ]);

        var upsellService = new PostPurchaseUpsellService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IInvoiceService>(),
            invoiceEditMock.Object,
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<BasketFactory>(),
            savedMethodMock.Object,
            _paymentService,
            _fixture.GetService<IPaymentProviderManager>(),
            upsellEngineMock.Object,
            new Mock<IUpsellAnalyticsService>().Object,
            _fixture.GetService<ICurrencyService>(),
            shippingMock.Object,
            _fixture.GetService<IOrderGroupingStrategyResolver>(),
            _fixture.GetService<IUpsellContextBuilder>(),
            _fixture.GetService<IInventoryService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            _fixture.GetService<IOptions<UpsellSettings>>(),
            NullLogger<PostPurchaseUpsellService>.Instance);

        var attemptA = await upsellService.AddToOrderAsync(new AddPostPurchaseUpsellParameters
        {
            InvoiceId = invoice.Id,
            UpsellRuleId = ruleId,
            ProductId = product.Id,
            Quantity = 1,
            SavedPaymentMethodId = methodAId
        });
        attemptA.Success.ShouldBeFalse();

        var attemptB = await upsellService.AddToOrderAsync(new AddPostPurchaseUpsellParameters
        {
            InvoiceId = invoice.Id,
            UpsellRuleId = ruleId,
            ProductId = product.Id,
            Quantity = 1,
            SavedPaymentMethodId = methodBId
        });
        attemptB.Success.ShouldBeFalse();

        // Retry with methodAId (identical payload) -> deterministic same key
        var attemptARetry = await upsellService.AddToOrderAsync(new AddPostPurchaseUpsellParameters
        {
            InvoiceId = invoice.Id,
            UpsellRuleId = ruleId,
            ProductId = product.Id,
            Quantity = 1,
            SavedPaymentMethodId = methodAId
        });
        attemptARetry.Success.ShouldBeFalse();

        // Retry with methodAId but different quantity/amount -> distinct bounded SHA-256 key
        var attemptADifferentAmount = await upsellService.AddToOrderAsync(new AddPostPurchaseUpsellParameters
        {
            InvoiceId = invoice.Id,
            UpsellRuleId = ruleId,
            ProductId = product.Id,
            Quantity = 2,
            SavedPaymentMethodId = methodAId
        });
        attemptADifferentAmount.Success.ShouldBeFalse();

        capturedKeys.Count.ShouldBe(4);
        capturedKeys.ShouldAllBe(k => k.StartsWith("pp:", StringComparison.Ordinal) && k.Length <= 51);
        capturedKeys[0].ShouldNotBe(capturedKeys[1]); // distinct when switching saved cards
        capturedKeys[2].ShouldBe(capturedKeys[0]);    // deterministic on identical retry
        capturedKeys[3].ShouldNotBe(capturedKeys[0]); // distinct when amount/quantity changes
        capturedKeys[3].ShouldNotBe(capturedKeys[1]);
    }

    [Fact]
    public async Task XB_09_PostPurchaseUpsellService_RejectsDisallowedCrossStoreWarehouse()
    {
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", IsDefault = false, RestrictWarehousesToAssigned = true };

        var dataBuilder = _fixture.CreateDataBuilder();
        var storeAWarehouse = dataBuilder.CreateWarehouse("Store A Warehouse");
        var storeBWarehouse = dataBuilder.CreateWarehouse("Store B Warehouse");
        var productRoot = dataBuilder.CreateProductRoot("Cross-Store Item");
        var product = dataBuilder.CreateProduct("Cross-Store Variant", productRoot, price: 30m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, storeAWarehouse);
        dataBuilder.CreateProductWarehouse(product, storeAWarehouse, stock: 10);

        var customer = dataBuilder.CreateCustomer();
        var invoice = dataBuilder.CreateInvoice(total: 100m, customer: customer);
        invoice.StoreId = storeB.Id;
        invoice.ShippingAddress.CountryCode = "GB";
        invoice.ExtendedData["PostPurchaseEligible"] = true;
        invoice.ExtendedData["PostPurchaseWindowEndsUtc"] = DateTime.UtcNow.AddMinutes(10).ToString("O");
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeContext = new StoreContext(new HttpContextAccessor());
        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeB.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeB);
        multiStoreMock.Setup(m => m.GetAllowedWarehouseIdsAsync(storeB.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { storeBWarehouse.Id });

        Guid? observedStoreIdDuringFulfillmentLookup = null;
        var shippingMock = new Mock<IShippingService>();
        shippingMock
            .Setup(x => x.GetFulfillmentOptionsForProductAsync(product.Id, "GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(() => observedStoreIdDuringFulfillmentLookup = storeContext.CurrentStoreId)
            .ReturnsAsync(new ProductFulfillmentOptionsDto
            {
                CanAddToOrder = true,
                FulfillingWarehouse = new FulfillmentWarehouseDto
                {
                    Id = storeAWarehouse.Id,
                    Name = storeAWarehouse.Name ?? "Store A Warehouse"
                }
            });

        var upsellService = new PostPurchaseUpsellService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IInvoiceService>(),
            _fixture.GetService<IInvoiceEditService>(),
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<BasketFactory>(),
            _fixture.GetService<ISavedPaymentMethodService>(),
            _paymentService,
            _fixture.GetService<IPaymentProviderManager>(),
            _fixture.GetService<IUpsellEngine>(),
            new Mock<IUpsellAnalyticsService>().Object,
            _fixture.GetService<ICurrencyService>(),
            shippingMock.Object,
            _fixture.GetService<IOrderGroupingStrategyResolver>(),
            _fixture.GetService<IUpsellContextBuilder>(),
            _fixture.GetService<IInventoryService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            _fixture.GetService<IOptions<UpsellSettings>>(),
            NullLogger<PostPurchaseUpsellService>.Instance,
            storeContext: storeContext,
            multiStoreService: multiStoreMock.Object);

        var previewResult = await upsellService.PreviewAddToOrderAsync(new PreviewPostPurchaseParameters
        {
            InvoiceId = invoice.Id,
            ProductId = product.Id,
            Quantity = 1
        });

        observedStoreIdDuringFulfillmentLookup.ShouldBe(storeB.Id);
        previewResult.ShouldNotBeNull();
        previewResult!.IsAvailable.ShouldBeFalse();
        previewResult.UnavailableReason.ShouldNotBeNull();
        previewResult.UnavailableReason!.ShouldContain("not available for fulfillment in this store", Case.Insensitive);
    }
}
