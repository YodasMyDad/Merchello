using System.Net;
using System.Text;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Handlers;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Handlers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.Mollie;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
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

namespace Merchello.Tests.Payments;

/// <summary>
/// Regression tests for Audit Batch B07 covering:
/// - S05-01 &amp; S05-04: Store-scoped webhook deduplication markers + cross-store payment &amp; subscription webhook isolation
/// - S05-02: PartiallyRefunded invoice payment links preserved and deactivated on cancellation
/// - S05-03: MolliePaymentProvider fail-closed invoiceId &amp; amount validation
/// - S07-03 &amp; XB-04: Resolved invoice store scope in PaymentService, DraftOrderCheckoutCompletionHandler, and PaymentLinkLifecycleHandler
/// - S07-05: XGraphics disposal in DraftOrderService.RenderQuotePdfAsync
/// </summary>
[Collection("Integration Tests")]
public class BatchB07PaymentsWebhooksAndDraftsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public BatchB07PaymentsWebhooksAndDraftsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task S05_01_And_S05_04_CrossStorePaymentAndSubscriptionWebhooks_DoNotPoisonOwningStoreDedupCache()
    {
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var (defaultStore, storeB) = await SeedTwoStoresAsync(multiStore);

        var builder = _fixture.CreateDataBuilder();
        var productRootB = builder.CreateProductRoot("Monthly Box", builder.CreateTaxGroup("Standard", 0m), builder.CreateProductType("Sub", "sub"));
        var productB = builder.CreateProduct("SUB-B07", productRootB, 25m);
        var invoiceB = builder.CreateInvoice(customerEmail: "storeb@example.com", total: 80m);
        invoiceB.StoreId = storeB.Id;
        var customerB = builder.CreateCustomer("subb@example.com");
        await builder.SaveChangesAsync();

        var subscriptionB = new Subscription
        {
            Id = Guid.NewGuid(),
            StoreId = storeB.Id,
            CustomerId = customerB.Id,
            ProductId = productB.Id,
            PaymentProviderAlias = "stripe",
            ProviderSubscriptionId = "sub_b07_storeb",
            PlanName = "Monthly Box",
            Status = SubscriptionStatus.Active,
            Amount = 25m,
            CurrencyCode = "USD",
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Quantity = 1
        };
        _fixture.DbContext.Subscriptions.Add(subscriptionB);
        await _fixture.DbContext.SaveChangesAsync();

        var securityService = new WebhookSecurityService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IRateLimiter>(),
            NullLogger<WebhookSecurityService>.Instance,
            storeContext);

        // Verify store-scoped marker isolation directly on WebhookSecurityService
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            securityService.MarkAsProcessed("stripe", "evt_direct_iso_b07");
            (await securityService.HasBeenProcessedAsync("stripe", "evt_direct_iso_b07")).ShouldBeTrue();
        }
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            (await securityService.HasBeenProcessedAsync("stripe", "evt_direct_iso_b07")).ShouldBeFalse();
        }

        // Mock payment provider that validates signature and returns PaymentCompleted for Invoice B
        var paymentEventResult = new WebhookProcessingResult
        {
            Success = true,
            EventType = WebhookEventType.PaymentCompleted,
            EventId = "evt_cross_pay_b07",
            TransactionId = "pi_cross_pay_b07",
            InvoiceId = invoiceB.Id,
            Amount = 80m,
            CurrencyCode = invoiceB.CurrencyCode
        };

        var currentWebhookResult = paymentEventResult;
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe"
        });
        providerMock.Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        providerMock.Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => currentWebhookResult);

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock.Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true }));

        var controller = new PaymentWebhookController(
            providerManagerMock.Object,
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<IInvoiceService>(),
            securityService,
            NullLogger<PaymentWebhookController>.Instance,
            storeContext,
            multiStore,
            _fixture.GetService<ISubscriptionService>());

        // 1. Deliver Store B's payment webhook to Default Store first -> MUST be ignored without poisoning Store B's dedup cache
        SetWebhookBody(controller, """{"id":"evt_cross_pay_b07"}""");
        var wrongStoreResp = await controller.HandleStoreScopedWebhook("stripe", defaultStore.StoreKey, CancellationToken.None);
        wrongStoreResp.ShouldBeOfType<OkObjectResult>();

        await using (var midDb = _fixture.CreateDbContext())
        {
            (await midDb.Payments.CountAsync(p => p.InvoiceId == invoiceB.Id)).ShouldBe(0);
        }

        // 2. Deliver the EXACT same EventId to Store B's endpoint -> MUST succeed and record payment
        SetWebhookBody(controller, """{"id":"evt_cross_pay_b07"}""");
        var rightStoreResp = await controller.HandleStoreScopedWebhook("stripe", storeB.StoreKey, CancellationToken.None);
        rightStoreResp.ShouldBeOfType<OkObjectResult>();

        await using (var verifyDb = _fixture.CreateDbContext())
        {
            var payments = await verifyDb.Payments.AsNoTracking().Where(p => p.InvoiceId == invoiceB.Id).ToListAsync();
            payments.Count.ShouldBe(1);
            payments[0].TransactionId.ShouldBe("pi_cross_pay_b07");
        }

        // 3. S05-04: Deliver Store B's SubscriptionCancelled webhook to Default Store first -> rejected, Store B untouched, cache NOT poisoned
        currentWebhookResult = new WebhookProcessingResult
        {
            Success = true,
            EventType = WebhookEventType.SubscriptionCancelled,
            EventId = "evt_cross_sub_b07",
            SubscriptionData = new SubscriptionWebhookData
            {
                ProviderSubscriptionId = "sub_b07_storeb"
            }
        };

        SetWebhookBody(controller, """{"id":"evt_cross_sub_b07"}""");
        var wrongSubResp = await controller.HandleStoreScopedWebhook("stripe", defaultStore.StoreKey, CancellationToken.None);
        wrongSubResp.ShouldBeOfType<OkObjectResult>();

        await using (var midSubDb = _fixture.CreateDbContext())
        {
            var sub = await midSubDb.Subscriptions.AsNoTracking().SingleAsync(s => s.Id == subscriptionB.Id);
            sub.Status.ShouldBe(SubscriptionStatus.Active);
        }

        // Now deliver same SubscriptionCancelled webhook to Store B -> transitions cleanly to Cancelled
        SetWebhookBody(controller, """{"id":"evt_cross_sub_b07"}""");
        var rightSubResp = await controller.HandleStoreScopedWebhook("stripe", storeB.StoreKey, CancellationToken.None);
        rightSubResp.ShouldBeOfType<OkObjectResult>();

        await using (var finalSubDb = _fixture.CreateDbContext())
        {
            var sub = await finalSubDb.Subscriptions.AsNoTracking().SingleAsync(s => s.Id == subscriptionB.Id);
            sub.Status.ShouldBe(SubscriptionStatus.Cancelled);
        }
    }

    [Fact]
    public async Task S05_02_PartiallyRefundedInvoice_PreservesPaymentLinkAndDeactivatesOnCancel()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(customerEmail: "link@example.com", total: 100m);
        var captured = builder.CreatePayment(invoice, amount: 50m, currencyCode: "USD");
        captured.PaymentType = PaymentType.Payment;
        captured.CaptureStatus = PaymentCaptureStatus.Captured;
        captured.PaymentSuccess = true;
        var partialRefund = builder.CreatePayment(invoice, amount: -20m, currencyCode: "USD");
        partialRefund.PaymentType = PaymentType.PartialRefund;
        partialRefund.PaymentSuccess = true;
        await builder.SaveChangesAsync();

        var deactivatedLinkId = (string?)null;
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsPaymentLinks = true
        });
        providerMock.Setup(p => p.CreatePaymentLinkAsync(It.IsAny<PaymentLinkRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentLinkResult.Created("https://pay.stripe.test/plink_b07", "plink_b07"));
        providerMock.Setup(p => p.DeactivatePaymentLinkAsync("plink_b07", It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((id, _) => deactivatedLinkId = id)
            .ReturnsAsync(true);

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        var registered = new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
        {
            ProviderAlias = "stripe",
            IsEnabled = true
        });
        providerManagerMock.Setup(m => m.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered);
        providerManagerMock.Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered);

        var linkService = new PaymentLinkService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providerManagerMock.Object,
            _fixture.GetService<IPaymentService>(),
            NullLogger<PaymentLinkService>.Instance,
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            _fixture.GetService<IStoreContext>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            _fixture.GetService<IMerchelloMultiStoreService>());

        var created = await linkService.CreatePaymentLinkAsync(invoice.Id, "stripe", "Admin");
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));

        // S05-02: PartiallyRefunded invoice with $70 balance due MUST still return active PaymentUrl & ProviderLinkId
        var linkInfo = await linkService.GetPaymentLinkForInvoiceAsync(invoice.Id);
        linkInfo.ShouldNotBeNull();
        linkInfo.PaymentUrl.ShouldBe("https://pay.stripe.test/plink_b07");
        linkInfo.ProviderLinkId.ShouldBe("plink_b07");
        linkInfo.IsPaid.ShouldBeFalse();

        // Lifecycle cancellation MUST deactivate the external payment link
        var lifecycleHandler = new PaymentLinkLifecycleHandler(
            linkService,
            _fixture.GetService<IPaymentService>(),
            NullLogger<PaymentLinkLifecycleHandler>.Instance,
            _fixture.GetService<IInvoiceService>(),
            _fixture.GetService<IStoreContext>(),
            _fixture.GetService<IMerchelloMultiStoreService>());

        await lifecycleHandler.HandleAsync(new InvoiceCancelledNotification(invoice, "Cancelled in test", 1), CancellationToken.None);
        deactivatedLinkId.ShouldBe("plink_b07");
    }

    [Fact]
    public async Task S05_03_MolliePaymentProvider_ProcessPaymentAsync_FailsClosedOnMissingInvoiceIdAndAmountMismatch()
    {
        var invoiceId = Guid.NewGuid();
        string responseJson = string.Empty;

        var httpHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
        });
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(httpHandler));

        var provider = new MolliePaymentProvider(
            NullLogger<MolliePaymentProvider>.Instance,
            _fixture.GetService<ICurrencyService>(),
            factoryMock.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["apiKey"] = "test_mollie_key_b07"
        }));

        // 1. Missing invoiceId metadata -> fails closed with invoice_mismatch
        responseJson = """{"id":"tr_missing_inv","status":"paid","amount":{"value":"100.00","currency":"EUR"},"metadata":{}}""";
        var missingMetaRes = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "mollie",
            SessionId = "tr_missing_inv",
            Amount = 100.00m,
            CurrencyCode = "EUR"
        });
        missingMetaRes.Success.ShouldBeFalse();
        missingMetaRes.ErrorCode.ShouldBe("invoice_mismatch");

        // 2. Underpaid amount mismatch -> fails closed with amount_mismatch
        responseJson = $$$"""{"id":"tr_underpaid","status":"paid","amount":{"value":"50.00","currency":"EUR"},"metadata":{"invoiceId":"{{{invoiceId}}}"}}""";
        var underpaidRes = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "mollie",
            SessionId = "tr_underpaid",
            Amount = 100.00m,
            CurrencyCode = "EUR"
        });
        underpaidRes.Success.ShouldBeFalse();
        underpaidRes.ErrorCode.ShouldBe("amount_mismatch");

        // 3. Matching invoiceId + exact amount -> succeeds
        responseJson = $$$"""{"id":"tr_valid","status":"paid","amount":{"value":"100.00","currency":"EUR"},"metadata":{"invoiceId":"{{{invoiceId}}}"}}""";
        var validRes = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "mollie",
            SessionId = "tr_valid",
            Amount = 100.00m,
            CurrencyCode = "EUR"
        });
        validRes.Success.ShouldBeTrue();
        validRes.Amount.ShouldBe(100.00m);
    }

    [Fact]
    public async Task S07_03_And_XB_04_RecordPaymentAndHandlers_ResolveOwningInvoiceStoreScope()
    {
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var (defaultStore, storeB) = await SeedTwoStoresAsync(multiStore);

        var builder = _fixture.CreateDataBuilder();
        var invoiceB = builder.CreateInvoice(customerEmail: "draftb@example.com", total: 60m);
        invoiceB.StoreId = storeB.Id;

        var draftB = new DraftOrder
        {
            Id = Guid.NewGuid(),
            StoreId = storeB.Id,
            DraftNumber = "DR-B07-001",
            Status = DraftOrderStatus.LinkSent,
            CustomerEmail = "draftb@example.com",
            CurrencyCode = invoiceB.CurrencyCode,
            CurrencySymbol = invoiceB.CurrencySymbol,
            StoreCurrencyCode = invoiceB.StoreCurrencyCode,
            SubTotal = 60m,
            Total = 60m,
            PaymentLinkToken = "tok_secret_b07",
            ConvertedInvoiceId = invoiceB.Id
        };
        invoiceB.ExtendedData[Constants.ExtendedDataKeys.DraftOrderId] = draftB.Id.ToString();
        _fixture.DbContext.DraftOrders.Add(draftB);
        await builder.SaveChangesAsync();

        // 1. Verify PaymentService.RecordPaymentAsync switches ambient store scope to Store B before publishing PaymentCreatedNotification
        Guid observedPaymentNotifyStoreId = Guid.Empty;
        var notifierMock = new Mock<IMerchelloNotificationPublisher>();
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<PaymentCreatedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<PaymentCreatedNotification, CancellationToken>((_, _) => observedPaymentNotifyStoreId = storeContext.CurrentStoreId)
            .Returns(Task.CompletedTask);

        var paymentService = new PaymentService(
            _fixture.GetService<IPaymentProviderManager>(),
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<PaymentFactory>(),
            _fixture.GetService<ICurrencyService>(),
            notifierMock.Object,
            _fixture.GetService<IRateLimiter>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            NullLogger<PaymentService>.Instance,
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            storeContext: storeContext,
            multiStoreService: multiStore);

        Payment recordedPayment;
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            var rec = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = invoiceB.Id,
                ProviderAlias = "manual",
                TransactionId = "tx_b07_scope_1",
                Amount = 60m,
                CurrencyCode = invoiceB.CurrencyCode
            });
            rec.Success.ShouldBeTrue(string.Join("; ", rec.Messages.Select(m => m.Message)));
            recordedPayment = rec.ResultObject!;
        }

        observedPaymentNotifyStoreId.ShouldBe(storeB.Id);

        // 2. S07-03: DraftOrderCheckoutCompletionHandler invoked under mismatched Default Store scope still completes Store B's DraftOrder
        var draftHandler = new DraftOrderCheckoutCompletionHandler(
            _fixture.GetService<IInvoiceService>(),
            _fixture.GetService<IDraftOrderService>(),
            NullLogger<DraftOrderCheckoutCompletionHandler>.Instance,
            _fixture.GetService<IPaymentService>(),
            storeContext,
            multiStore);

        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            await draftHandler.HandleAsync(new PaymentCreatedNotification(recordedPayment), CancellationToken.None);
        }

        await using (var verifyDb = _fixture.CreateDbContext())
        {
            var updatedDraft = await verifyDb.DraftOrders.AsNoTracking().SingleAsync(d => d.Id == draftB.Id);
            updatedDraft.Status.ShouldBe(DraftOrderStatus.Completed);
            updatedDraft.PaymentLinkToken.ShouldBeNull();
        }

        // 3. XB-04: PaymentLinkLifecycleHandler invoked under mismatched Default Store scope resolves Store B before querying PaymentLinkService
        Guid observedLinkStoreId = Guid.Empty;
        var linkServiceMock = new Mock<IPaymentLinkService>();
        linkServiceMock
            .Setup(s => s.GetPaymentLinkForInvoiceAsync(invoiceB.Id, It.IsAny<CancellationToken>()))
            .Callback(() => observedLinkStoreId = storeContext.CurrentStoreId)
            .ReturnsAsync((PaymentLinkInfo?)null);

        var lifecycleHandler = new PaymentLinkLifecycleHandler(
            linkServiceMock.Object,
            _fixture.GetService<IPaymentService>(),
            NullLogger<PaymentLinkLifecycleHandler>.Instance,
            _fixture.GetService<IInvoiceService>(),
            storeContext,
            multiStore);

        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            await lifecycleHandler.HandleAsync(new InvoiceCancelledNotification(invoiceB, "Cancelled in test", 1), CancellationToken.None);
        }

        observedLinkStoreId.ShouldBe(storeB.Id);
    }

    [Fact]
    public async Task S07_05_DraftOrderService_RenderQuotePdfAsync_ReturnsValidPdfBytes()
    {
        var draft = new DraftOrder
        {
            Id = Guid.NewGuid(),
            DraftNumber = "DR-PDF-B07",
            Status = DraftOrderStatus.Open,
            CustomerEmail = "quote@example.com",
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            StoreCurrencyCode = "USD",
            SubTotal = 40m,
            Tax = 8m,
            Total = 48m,
            LineItems =
            [
                new DraftOrderLineItem
                {
                    Id = Guid.NewGuid(),
                    Name = "Pro Widget",
                    Sku = "PRO-1",
                    Quantity = 2,
                    UnitPrice = 20m,
                    SortOrder = 0
                }
            ]
        };
        _fixture.DbContext.DraftOrders.Add(draft);
        await _fixture.DbContext.SaveChangesAsync();

        var draftService = _fixture.GetService<IDraftOrderService>();
        var rendered = await draftService.RenderQuotePdfAsync(draft.Id);

        rendered.ShouldNotBeNull();
        rendered.ContentType.ShouldBe("application/pdf");
        rendered.Content.Length.ShouldBeGreaterThan(100);
        Encoding.ASCII.GetString(rendered.Content, 0, 5).ShouldBe("%PDF-");
    }

    private async Task<(MerchelloStore DefaultStore, MerchelloStore StoreB)> SeedTwoStoresAsync(IMerchelloMultiStoreService multiStore)
    {
        var defaultStore = await _fixture.DbContext.MerchelloStores.AsNoTracking().FirstOrDefaultAsync(s => s.IsDefault);
        if (defaultStore == null)
        {
            defaultStore = new MerchelloStore
            {
                Id = Guid.NewGuid(),
                StoreKey = "default",
                DisplayName = "Default Store",
                IsDefault = true,
                IsActive = true
            };
            _fixture.DbContext.MerchelloStores.Add(defaultStore);
            await _fixture.DbContext.SaveChangesAsync();
        }

        var storeB = (await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-b07",
            DisplayName = "Store B"
        })).ResultObject!;

        return (defaultStore, storeB);
    }

    private static void SetWebhookBody(ControllerBase controller, string body)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        ctx.Request.ContentType = "application/json";
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
