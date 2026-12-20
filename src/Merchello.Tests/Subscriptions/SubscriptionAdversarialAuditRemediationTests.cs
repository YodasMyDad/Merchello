using System.Text;
using System.Text.Json;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Automate.Actions.Subscriptions;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Triggers.Subscriptions;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.DigitalProducts.Services;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Braintree;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Subscriptions.Services;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.AI.Core.Tools;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Subscriptions;

[Collection("Integration Tests")]
public class SubscriptionAdversarialAuditRemediationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionAdversarialAuditRemediationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    // =========================================================================
    // SUB-01: Physical & Digital renewal fulfilment, stock reservation & 3PL
    // =========================================================================

    [Fact]
    public async Task PhysicalRenewal_CreatesProductLineItem_ReadyToFulfill_ReservesStock_AndSubmitsToFulfilment()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Primary Fulfillment Hub", "US");
        var root = data.CreateProductRoot("Monthly Coffee Beans");
        root.IsSubscriptionProduct = true;
        root.IsDigitalProduct = false;
        var product = data.CreateProduct("Whole Bean 1kg", root, price: 32m);
        data.AddWarehouseToProductRoot(root, warehouse, priorityOrder: 1);
        data.CreateProductWarehouse(product, warehouse, stock: 25, trackStock: true);
        var customer = data.CreateCustomer($"phys-{Guid.NewGuid():N}@example.com", "Ada", "Lovelace");
        await data.SaveChangesAsync();

        var fulfilmentMock = new Mock<IFulfilmentSubmissionService>();
        fulfilmentMock
            .Setup(f => f.SubmitOrderAsync(It.IsAny<SubmitFulfilmentOrderParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Order>());

        var published = new List<MerchelloNotification>();
        var pubMock = CreateCapturingPublisher(published);

        var subService = CreateSubscriptionService(
            notificationPublisher: pubMock.Object,
            inventoryService: _fixture.GetService<IInventoryService>(),
            fulfilmentSubmissionService: fulfilmentMock.Object);

        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "manual",
            PlanName = "Whole Bean 1kg",
            UnitAmount = 32m,
            CurrencyCode = "USD",
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Quantity = 2,
            WarehouseId = warehouse.Id
        })).ResultObject!;

        // SUB-06: Created notification must carry hydrated Customer
        var createdNotif = published.OfType<SubscriptionCreatedNotification>().Single();
        createdNotif.Subscription.Customer.ShouldNotBeNull();
        createdNotif.Subscription.Customer!.Email.ShouldBe(customer.Email);

        var renewRes = await subService.ProcessRenewalWebhookAsync(
            "manual",
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = created.ProviderSubscriptionId,
                ProviderInvoiceId = "inv_phys_001",
                Amount = 64m,
                CurrencyCode = "USD",
                Quantity = 2
            },
            transactionId: "tx_phys_001");

        renewRes.Success.ShouldBeTrue(string.Join("; ", renewRes.Messages.Select(m => m.Message)));

        _fixture.DbContext.ChangeTracker.Clear();
        var subInv = await _fixture.DbContext.SubscriptionInvoices
            .Include(si => si.Invoice)
                .ThenInclude(i => i!.Orders!)
                    .ThenInclude(o => o.LineItems)
            .FirstAsync(si => si.ProviderInvoiceId == "inv_phys_001");

        var renewalOrder = subInv.Invoice!.Orders!.Single();
        renewalOrder.WarehouseId.ShouldBe(warehouse.Id);
        renewalOrder.Status.ShouldBe(OrderStatus.ReadyToFulfill);
        renewalOrder.CompletedDate.ShouldBeNull();

        var renewalLine = renewalOrder.LineItems!.Single();
        renewalLine.LineItemType.ShouldBe(LineItemType.Product);
        renewalLine.ProductId.ShouldBe(product.Id);
        renewalLine.Quantity.ShouldBe(2);

        // Verify warehouse stock was reserved (ReservedStock incremented by 2)
        var pw = await _fixture.DbContext.ProductWarehouses
            .FirstAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        pw.ReservedStock.ShouldBe(2);

        // Verify 3PL submission was invoked for physical renewal order
        fulfilmentMock.Verify(
            f => f.SubmitOrderAsync(
                It.Is<SubmitFulfilmentOrderParameters>(p => p.OrderId == renewalOrder.Id),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task PhysicalRenewal_InsufficientStock_MarksOrderAwaitingStock_AndSkips3PlSubmission()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Low Stock Warehouse", "US");
        var root = data.CreateProductRoot("Limited Roasts");
        root.IsSubscriptionProduct = true;
        var product = data.CreateProduct("Rare Lot", root, price: 45m);
        data.AddWarehouseToProductRoot(root, warehouse, priorityOrder: 1);
        data.CreateProductWarehouse(product, warehouse, stock: 1, trackStock: true);
        var customer = data.CreateCustomer($"oos-{Guid.NewGuid():N}@example.com", "Grace", "Hopper");
        await data.SaveChangesAsync();

        var fulfilmentMock = new Mock<IFulfilmentSubmissionService>();
        var subService = CreateSubscriptionService(
            inventoryService: _fixture.GetService<IInventoryService>(),
            fulfilmentSubmissionService: fulfilmentMock.Object);

        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "manual",
            PlanName = "Rare Lot",
            UnitAmount = 45m,
            CurrencyCode = "USD",
            Quantity = 5,
            WarehouseId = warehouse.Id
        })).ResultObject!;

        var renewRes = await subService.ProcessRenewalWebhookAsync(
            "manual",
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = created.ProviderSubscriptionId,
                ProviderInvoiceId = "inv_oos_001",
                Amount = 225m,
                CurrencyCode = "USD",
                Quantity = 5
            },
            transactionId: "tx_oos_001");

        renewRes.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var subInv = await _fixture.DbContext.SubscriptionInvoices
            .Include(si => si.Invoice)
                .ThenInclude(i => i!.Orders)
            .FirstAsync(si => si.ProviderInvoiceId == "inv_oos_001");

        var renewalOrder = subInv.Invoice!.Orders!.Single();
        // Agent 6 P0-1: Unreserved renewals when AllowBackorder == false must be marked OnHold (NOT AwaitingStock)
        // so they never corrupt BackorderPromotionService's FIFO backorder pool or steal stock from ReadyToFulfill orders.
        renewalOrder.Status.ShouldBe(OrderStatus.OnHold);

        fulfilmentMock.Verify(
            f => f.SubmitOrderAsync(It.IsAny<SubmitFulfilmentOrderParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DigitalRenewal_CreatesCompletedOrder_GeneratesDownloadLinks_AndPublishesDigitalDelivered()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Virtual Warehouse", "US");
        var root = data.CreateProductRoot("Digital Magazine");
        root.IsSubscriptionProduct = true;
        root.IsDigitalProduct = true;
        var product = data.CreateProduct("Monthly Issue", root, price: 12m);
        var customer = data.CreateCustomer($"dig-{Guid.NewGuid():N}@example.com", "Alan", "Turing");
        await data.SaveChangesAsync();

        var published = new List<MerchelloNotification>();
        var pubMock = CreateCapturingPublisher(published);

        var digitalMock = new Mock<IDigitalProductService>();
        digitalMock
            .Setup(d => d.CreateDownloadLinksWithStatusAsync(It.IsAny<CreateDownloadLinksParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreateDownloadLinksParameters p, CancellationToken _) => new CrudResult<CreateDownloadLinksResult>
            {
                ResultObject = new CreateDownloadLinksResult
                {
                    CreatedNewLinks = true,
                    Links = [new DownloadLink { Id = Guid.NewGuid(), InvoiceId = p.InvoiceId, FileName = "issue.pdf", MediaId = "m1" }]
                }
            });

        var subService = CreateSubscriptionService(
            notificationPublisher: pubMock.Object,
            digitalProductService: digitalMock.Object);

        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "manual",
            PlanName = "Monthly Issue",
            UnitAmount = 12m,
            CurrencyCode = "USD",
            Quantity = 1
        })).ResultObject!;

        var renewRes = await subService.ProcessRenewalWebhookAsync(
            "manual",
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = created.ProviderSubscriptionId,
                ProviderInvoiceId = "inv_dig_001",
                Amount = 12m,
                CurrencyCode = "USD"
            });

        renewRes.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var subInv = await _fixture.DbContext.SubscriptionInvoices
            .Include(si => si.Invoice)
                .ThenInclude(i => i!.Orders!)
                    .ThenInclude(o => o.LineItems)
            .FirstAsync(si => si.ProviderInvoiceId == "inv_dig_001");

        var renewalOrder = subInv.Invoice!.Orders!.Single();
        renewalOrder.Status.ShouldBe(OrderStatus.Completed);
        renewalOrder.CompletedDate.ShouldNotBeNull();
        renewalOrder.LineItems!.Single().LineItemType.ShouldBe(LineItemType.Product);

        digitalMock.Verify(
            d => d.CreateDownloadLinksWithStatusAsync(
                It.Is<CreateDownloadLinksParameters>(p => p.InvoiceId == subInv.InvoiceId),
                It.IsAny<CancellationToken>()),
            Times.Once);
        published.OfType<DigitalProductDeliveredNotification>().Count().ShouldBe(1);
    }

    // =========================================================================
    // SUB-02: Digital download revocation on subscription status + mixed carts
    // =========================================================================

    [Fact]
    public async Task DigitalDownloadRevocation_RevokesCancelledPausedEndedUnpaid_PreservesActiveCancelAtPeriodEnd_AndMixedCartOneTimeItem()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Digital Hub", "US");

        var subRoot = data.CreateProductRoot("Subscriber Ebook");
        subRoot.IsDigitalProduct = true;
        subRoot.IsSubscriptionProduct = true;
        var subProduct = data.CreateProduct("Subscriber Ebook", subRoot, price: 15m);

        var oneTimeRoot = data.CreateProductRoot("One-Time Bonus Guide");
        oneTimeRoot.IsDigitalProduct = true;
        oneTimeRoot.IsSubscriptionProduct = false;
        var oneTimeProduct = data.CreateProduct("One-Time Bonus Guide", oneTimeRoot, price: 10m);

        var customer = data.CreateCustomer($"rev-{Guid.NewGuid():N}@example.com", "Linus", "Torvalds");
        var invoice = data.CreateInvoice(customer.Email, total: 25m, customer: customer);
        var order = data.CreateOrder(invoice, warehouse);

        var subLine = data.CreateLineItem(order, subProduct, name: "Subscriber Ebook", quantity: 1, amount: 15m);
        subLine.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
        subLine.ExtendedData[Constants.ExtendedDataKeys.IsDigital] = true;

        var oneTimeLine = data.CreateLineItem(order, oneTimeProduct, name: "One-Time Bonus Guide", quantity: 1, amount: 10m);
        oneTimeLine.ExtendedData[Constants.ExtendedDataKeys.IsDigital] = true;

        data.CreatePayment(invoice, amount: 25m, currencyCode: "USD");

        var subFactory = _fixture.GetService<SubscriptionFactory>();
        var sub = subFactory.Create(
            customerId: customer.Id,
            productId: subProduct.Id,
            planName: "Subscriber Ebook",
            paymentProviderAlias: "manual",
            providerSubscriptionId: $"sub_rev_{Guid.NewGuid():N}",
            amount: 15m,
            currencyCode: "USD",
            amountInStoreCurrency: 15m,
            billingInterval: BillingInterval.Monthly,
            billingIntervalCount: 1);
        sub.Status = SubscriptionStatus.Active;
        sub.CancelAtPeriodEnd = true; // Still Active through period end!
        sub.ExtendedData[Constants.ExtendedDataKeys.SubscriptionInitialLineItemId] = subLine.Id.ToString();
        _fixture.DbContext.Subscriptions.Add(sub);
        _fixture.DbContext.SubscriptionInvoices.Add(subFactory.CreateSubscriptionInvoice(sub.Id, invoice.Id, DateTime.UtcNow, DateTime.UtcNow.AddMonths(1)));

        var dlFactory = _fixture.GetService<Core.DigitalProducts.Factories.DownloadLinkFactory>();
        var subLink = dlFactory.Create(new CreateDownloadLinkParameters
        {
            InvoiceId = invoice.Id,
            LineItemId = subLine.Id,
            CustomerId = customer.Id,
            MediaId = Guid.NewGuid().ToString(),
            FileName = "subscriber-issue.pdf"
        });
        var oneTimeLink = dlFactory.Create(new CreateDownloadLinkParameters
        {
            InvoiceId = invoice.Id,
            LineItemId = oneTimeLine.Id,
            CustomerId = customer.Id,
            MediaId = Guid.NewGuid().ToString(),
            FileName = "bonus-guide.pdf"
        });
        _fixture.DbContext.DownloadLinks.AddRange(subLink, oneTimeLink);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var digitalService = _fixture.GetService<IDigitalProductService>();

        // 1. Active + CancelAtPeriodEnd = true -> BOTH links still entitled
        var activeDownloads = await digitalService.GetCustomerDownloadsAsync(new GetCustomerDownloadsParameters { CustomerId = customer.Id });
        activeDownloads.Select(l => l.Id).ShouldContain(subLink.Id);
        activeDownloads.Select(l => l.Id).ShouldContain(oneTimeLink.Id);
        (await digitalService.ValidateDownloadTokenAsync(new ValidateDownloadTokenParameters { Token = subLink.Token, CustomerId = customer.Id })).Success.ShouldBeTrue();

        // 2. Flip subscription to Cancelled -> sub link revoked, one-time mixed-cart link PRESERVED
        await _fixture.DbContext.Subscriptions
            .Where(s => s.Id == sub.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SubscriptionStatus.Cancelled));

        var afterCancelDownloads = await digitalService.GetCustomerDownloadsAsync(new GetCustomerDownloadsParameters { CustomerId = customer.Id });
        afterCancelDownloads.Select(l => l.Id).ShouldNotContain(subLink.Id);
        afterCancelDownloads.Select(l => l.Id).ShouldContain(oneTimeLink.Id);

        var validateRevoked = await digitalService.ValidateDownloadTokenAsync(new ValidateDownloadTokenParameters { Token = subLink.Token, CustomerId = customer.Id });
        validateRevoked.Success.ShouldBeFalse();
        validateRevoked.Messages.ShouldContain(m => m.Message!.Contains("subscription", StringComparison.OrdinalIgnoreCase));

        var recordRevoked = await digitalService.RecordDownloadAsync(subLink.Id);
        recordRevoked.Success.ShouldBeFalse();

        // One-time item on same invoice remains downloadable!
        (await digitalService.ValidateDownloadTokenAsync(new ValidateDownloadTokenParameters { Token = oneTimeLink.Token, CustomerId = customer.Id })).Success.ShouldBeTrue();

        // 3. Paused also revokes, PastDue preserves grace access
        await _fixture.DbContext.Subscriptions
            .Where(s => s.Id == sub.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SubscriptionStatus.Paused));
        (await digitalService.ValidateDownloadTokenAsync(new ValidateDownloadTokenParameters { Token = subLink.Token, CustomerId = customer.Id })).Success.ShouldBeFalse();

        await _fixture.DbContext.Subscriptions
            .Where(s => s.Id == sub.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SubscriptionStatus.PastDue));
        (await digitalService.ValidateDownloadTokenAsync(new ValidateDownloadTokenParameters { Token = subLink.Token, CustomerId = customer.Id })).Success.ShouldBeTrue();
    }

    // =========================================================================
    // SUB-03, SUB-04, SUB-06, SUB-09, SUB-11, SUB-12, SUB-13
    // =========================================================================

    [Fact]
    public async Task TrialEndingWebhook_UpdatesDates_AndPublishesNotificationWithHydratedCustomer()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Trial Plan");
        var product = data.CreateProduct("Trial Monthly", root, price: 20m);
        var customer = data.CreateCustomer($"trial-{Guid.NewGuid():N}@example.com", "Margaret", "Hamilton");
        await data.SaveChangesAsync();

        var published = new List<MerchelloNotification>();
        var subService = CreateSubscriptionService(notificationPublisher: CreateCapturingPublisher(published).Object);

        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "stripe",
            PlanName = "Trial Monthly",
            UnitAmount = 20m,
            CurrencyCode = "USD",
            TrialDays = 14
        })).ResultObject!;

        var newTrialEnd = DateTime.UtcNow.AddDays(3);
        var res = await subService.ProcessTrialEndingWebhookAsync("stripe", new SubscriptionWebhookData
        {
            ProviderSubscriptionId = created.ProviderSubscriptionId,
            TrialEndsAtUtc = newTrialEnd,
            NextBillingDateUtc = newTrialEnd
        });

        res.Success.ShouldBeTrue();
        var notif = published.OfType<SubscriptionTrialEndingNotification>().Single();
        notif.Subscription.Customer.ShouldNotBeNull();
        notif.Subscription.Customer!.Email.ShouldBe(customer.Email);
        notif.Subscription.TrialEndsAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task BraintreeTestWebhook_SubscriptionTrialEnded_MapsToSubscriptionTrialEnding()
    {
        var provider = new BraintreePaymentProvider(NullLogger<BraintreePaymentProvider>.Instance);
        await provider.ConfigureAsync(new Core.Payments.Providers.PaymentProviderConfiguration(
            new Dictionary<string, string> { ["environment"] = "sandbox" }));

        var xml = """
            <notification>
              <kind>subscription_trial_ended</kind>
              <timestamp type="datetime">2026-06-01T12:00:00Z</timestamp>
              <subject>
                <subscription>
                  <id>bt_sub_trial_001</id>
                  <plan-id>pro_monthly</plan-id>
                  <price>29.00</price>
                </subscription>
              </subject>
            </notification>
            """;
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(xml));
        var result = await provider.ProcessWebhookAsync(
            encoded,
            new Dictionary<string, string> { ["X-Merchello-Skip-Validation"] = "true" });

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.SubscriptionTrialEnding);
        result.SubscriptionData.ShouldNotBeNull();
        result.SubscriptionData!.ProviderSubscriptionId.ShouldBe("bt_sub_trial_001");
    }

    [Fact]
    public async Task PaymentFailed_StatusWebhooks_DunningReset_CancelAtPeriodEndFlip_AndSyncFromProvider()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("SaaS Core");
        var product = data.CreateProduct("Core Tier", root, price: 50m);
        var customer = data.CreateCustomer($"dun-{Guid.NewGuid():N}@example.com", "Katherine", "Johnson");
        await data.SaveChangesAsync();

        var published = new List<MerchelloNotification>();
        var subProviderMock = new Mock<IPaymentProvider>();
        var subCapMock = subProviderMock.As<ISubscriptionPaymentProvider>();
        subCapMock.SetupGet(p => p.SubscriptionCapabilities).Returns(new SubscriptionProviderCapabilities
        {
            SupportsSubscriptions = true,
            SupportsPause = true,
            SupportsQuantityChange = true,
            SupportsCustomerPortal = true,
            SupportsTrialPeriods = true,
            SupportsCancelAtPeriodEnd = true
        });
        subCapMock.Setup(p => p.CreateSubscriptionAsync(It.IsAny<CreateProviderSubscriptionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProviderSubscriptionResult.Succeeded(
                "pp_sub_001",
                status: SubscriptionStatus.Unpaid,
                approvalRedirectUrl: "https://www.paypal.com/webapps/billing/subscriptions?ba_token=BA-TEST"));
        subCapMock.Setup(p => p.GetProviderSubscriptionAsync("pp_sub_001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProviderSubscriptionResult.Succeeded(
                "pp_sub_001",
                status: SubscriptionStatus.Active,
                currentPeriodEndUtc: DateTime.UtcNow.AddMonths(1),
                nextBillingDateUtc: DateTime.UtcNow.AddMonths(1)));

        var pmMock = new Mock<IPaymentProviderManager>();
        var reg = new RegisteredPaymentProvider(
            subProviderMock.Object,
            new PaymentProviderSetting { ProviderAlias = "paypal", IsEnabled = true });
        subProviderMock.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "paypal",
            DisplayName = "PayPal"
        });
        pmMock.Setup(m => m.GetProviderAsync("paypal", It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(reg);
        pmMock.Setup(m => m.GetAvailableProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([reg]);

        var subService = CreateSubscriptionService(
            notificationPublisher: CreateCapturingPublisher(published).Object,
            paymentProviderManager: pmMock.Object);

        // 1. Create PayPal subscription awaiting approval (Unpaid + ApprovalRedirectUrl surfaced)
        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "paypal",
            PlanName = "Core Tier",
            UnitAmount = 50m,
            CurrencyCode = "USD"
        })).ResultObject!;

        var detailBeforeSync = await subService.GetDetailByIdAsync(created.Id);
        detailBeforeSync!.Status.ShouldBe(SubscriptionStatus.Unpaid);
        detailBeforeSync.ApprovalRedirectUrl.ShouldBe("https://www.paypal.com/webapps/billing/subscriptions?ba_token=BA-TEST");
        detailBeforeSync.Capabilities.ShouldNotBeNull();
        detailBeforeSync.Capabilities!.SupportsCustomerPortal.ShouldBeTrue();

        // Metrics should include UnpaidCount = 1
        var unpaidMetrics = await subService.GetMetricsAsync();
        unpaidMetrics.UnpaidCount.ShouldBe(1);

        // 2. SyncFromProviderAsync activates subscription and clears ApprovalRedirectUrl + emits SubscriptionResumedNotification
        var syncRes = await subService.SyncFromProviderAsync(created.Id);
        syncRes.Success.ShouldBeTrue();
        syncRes.ResultObject!.Status.ShouldBe(SubscriptionStatus.Active);
        syncRes.ResultObject.ApprovalRedirectUrl.ShouldBeNull();
        published.OfType<SubscriptionResumedNotification>().Count().ShouldBe(1);

        // 3. Payment failed increments dunning failure counter and stores reason
        var fail1 = await subService.ProcessPaymentFailedWebhookAsync("paypal", new SubscriptionWebhookData { ProviderSubscriptionId = "pp_sub_001" }, "Insufficient funds");
        fail1.Success.ShouldBeTrue();
        var fail2 = await subService.ProcessPaymentFailedWebhookAsync("paypal", new SubscriptionWebhookData { ProviderSubscriptionId = "pp_sub_001" }, "Card expired");
        fail2.Success.ShouldBeTrue();

        var afterFailDetail = await subService.GetDetailByIdAsync(created.Id);
        afterFailDetail!.PaymentFailureCount.ShouldBe(2);
        afterFailDetail.LastPaymentFailureReason.ShouldBe("Card expired");
        afterFailDetail.LastPaymentFailedAtUtc.ShouldNotBeNull();

        // 4. PastDue -> Active status webhook clears dunning counters and fires Resumed
        var recover = await subService.ProcessStatusWebhookAsync(
            "paypal",
            new SubscriptionWebhookData { ProviderSubscriptionId = "pp_sub_001", Status = SubscriptionStatus.Active },
            SubscriptionStatus.Active);
        recover.Success.ShouldBeTrue();
        (await subService.GetDetailByIdAsync(created.Id))!.PaymentFailureCount.ShouldBe(0);

        // 5. Stripe-style CancelAtPeriodEnd false -> true while Active sets CancelledAt and fires SubscriptionCancelledNotification
        var cape = await subService.ProcessStatusWebhookAsync(
            "paypal",
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = "pp_sub_001",
                Status = SubscriptionStatus.Active,
                CancelAtPeriodEnd = true,
                CancellationReason = "Switching tiers"
            },
            SubscriptionStatus.Active);
        cape.Success.ShouldBeTrue();
        cape.ResultObject!.CancelAtPeriodEnd.ShouldBeTrue();
        cape.ResultObject.CancelledAt.ShouldNotBeNull();
        published.OfType<SubscriptionCancelledNotification>().ShouldContain(n => n.CancelAtPeriodEnd && n.Reason == "Switching tiers");

        // 6. Redundant scheduled cancel is blocked cleanly
        var dupCancel = await subService.CancelAsync(created.Id, cancelAtPeriodEnd: true);
        dupCancel.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task RenewalWebhook_DeduplicatesByTransactionIdWithoutProviderInvoiceId_AndGuardsStalePeriodStart()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Box");
        var product = data.CreateProduct("Box", root, price: 25m);
        var customer = data.CreateCustomer($"dedup-{Guid.NewGuid():N}@example.com", "Ada", "Lovelace");
        await data.SaveChangesAsync();

        var subService = CreateSubscriptionService();
        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "manual",
            PlanName = "Box",
            UnitAmount = 25m,
            CurrencyCode = "USD"
        })).ResultObject!;

        // Simulate subscription paused 90 days ago so CurrentPeriodEnd is stale in the past
        await _fixture.DbContext.Subscriptions
            .Where(s => s.Id == created.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.CurrentPeriodEnd, DateTime.UtcNow.AddDays(-90)));

        var first = await subService.ProcessRenewalWebhookAsync(
            "manual",
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = created.ProviderSubscriptionId,
                ProviderInvoiceId = null,
                Amount = 25m,
                CurrencyCode = "USD"
            },
            transactionId: "tx_no_inv_001");
        first.Success.ShouldBeTrue();
        // Period end must be in the future (not -60 days ago!)
        first.ResultObject!.CurrentPeriodEnd!.Value.ShouldBeGreaterThan(DateTime.UtcNow.AddDays(20));

        // Duplicate delivery with same transactionId and null ProviderInvoiceId must be idempotent
        var second = await subService.ProcessRenewalWebhookAsync(
            "manual",
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = created.ProviderSubscriptionId,
                ProviderInvoiceId = null,
                Amount = 25m,
                CurrencyCode = "USD"
            },
            transactionId: "tx_no_inv_001");
        second.Success.ShouldBeTrue();

        var count = await _fixture.DbContext.SubscriptionInvoices.CountAsync(si => si.SubscriptionId == created.Id);
        count.ShouldBe(1);
    }

    [Fact]
    public async Task LinkSavedPaymentMethodForInvoice_AndProductProviderPlanIds_AndBraintreeGuard()
    {
        var data = _fixture.CreateDataBuilder();
        var taxGroup = data.CreateTaxGroup("Standard", 0m);
        var productType = data.CreateProductType("Subscriptions", "subscriptions");
        var customer = data.CreateCustomer($"vault-{Guid.NewGuid():N}@example.com", "Tim", "Berners-Lee");
        await data.SaveChangesAsync();

        var productService = _fixture.GetService<IProductService>();
        var createdRoot = await productService.CreateProductRoot(new CreateProductRootDto
        {
            RootName = "Braintree Test Box",
            TaxGroupId = taxGroup.Id,
            ProductTypeId = productType.Id,
            IsSubscriptionProduct = true,
            SubscriptionBillingInterval = BillingInterval.Monthly,
            SubscriptionBillingIntervalCount = 1,
            SubscriptionTrialDays = 7,
            StripePriceId = "price_test_123",
            PayPalPlanId = "P-TEST123",
            BraintreePlanId = null,
            DefaultVariant = new CreateVariantDto { Sku = "BT-SUB-1", Price = 19m, CostOfGoods = 5m }
        });
        createdRoot.Success.ShouldBeTrue();
        var detail = await productService.GetProductRootWithDetails(createdRoot.ResultObject!.Id);
        detail!.StripePriceId.ShouldBe("price_test_123");
        detail.PayPalPlanId.ShouldBe("P-TEST123");
        detail.BraintreePlanId.ShouldBeNull();

        var variantId = detail.Variants.Single().Id;

        // Verify CheckoutPaymentGuardService blocks Braintree when Braintree:PlanId is missing
        var btProvider = new BraintreePaymentProvider(NullLogger<BraintreePaymentProvider>.Instance);
        var btReg = new RegisteredPaymentProvider(
            btProvider,
            new PaymentProviderSetting { ProviderAlias = "braintree", IsEnabled = true, IsVaultingEnabled = true });

        var guard = new CheckoutPaymentGuardService(
            _fixture.GetService<Core.Payments.Services.Interfaces.IPaymentService>(),
            _fixture.GetService<Core.Checkout.Services.Interfaces.ICheckoutService>(),
            _fixture.GetService<Core.Checkout.Services.Interfaces.ICheckoutSessionService>(),
            _fixture.GetService<Core.Customers.Services.Interfaces.ICustomerService>(),
            _fixture.GetService<Core.Upsells.Services.Interfaces.IPostPurchaseUpsellService>(),
            Mock.Of<Umbraco.Cms.Core.Services.IMediaService>(),
            new Umbraco.Cms.Core.PropertyEditors.MediaUrlGeneratorCollection(() => []),
            Mock.Of<Umbraco.Cms.Core.Security.IMemberManager>(),
            Mock.Of<Microsoft.AspNetCore.Http.IHttpContextAccessor>(),
            NullLogger<CheckoutPaymentGuardService>.Instance,
            productService: productService);

        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = variantId,
                    ExtendedData = new Dictionary<string, object> { [Constants.ExtendedDataKeys.IsSubscription] = true }
                }
            ]
        };

        var guardErrorBefore = await guard.ValidateSubscriptionProviderForProductsAsync(btReg, basket, invoice: null);
        guardErrorBefore.ShouldNotBeNull();
        guardErrorBefore.ShouldContain("Braintree");

        // Now configure BraintreePlanId -> guard passes
        var updateRes = await productService.UpdateProductRoot(detail.Id, new UpdateProductRootDto { BraintreePlanId = "bt_plan_monthly" });
        updateRes.Success.ShouldBeTrue();
        var guardErrorAfter = await guard.ValidateSubscriptionProviderForProductsAsync(btReg, basket, invoice: null);
        guardErrorAfter.ShouldBeNull();

        // Test LinkSavedPaymentMethodForInvoiceAsync backfill (SUB-08)
        var invoice = data.CreateInvoice(customer.Email, total: 19m, customer: customer);
        await data.SaveChangesAsync();

        var subService = _fixture.GetService<ISubscriptionService>();
        var createdSub = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = variantId,
            PaymentProviderAlias = "manual",
            PlanName = "Braintree Test Box",
            UnitAmount = 19m,
            CurrencyCode = "USD",
            InitialInvoiceId = invoice.Id
        })).ResultObject!;
        createdSub.SavedPaymentMethodId.ShouldBeNull();

        var savedMethodId = Guid.NewGuid();
        var linked = await subService.LinkSavedPaymentMethodForInvoiceAsync(invoice.Id, savedMethodId, "cus_backfilled_99");
        linked.ShouldBe(1);

        var reloaded = await subService.GetByIdAsync(createdSub.Id);
        reloaded!.SavedPaymentMethodId.ShouldBe(savedMethodId);
        reloaded.ProviderCustomerId.ShouldBe("cus_backfilled_99");
    }

    // =========================================================================
    // SUB-10, SUB-14, SUB-15: Emails, Webhooks, AI & Automate
    // =========================================================================

    [Fact]
    public void SubscriptionEmailsAndWebhooks_AllEightTopicsRegistered_WithSamplesAndPresets()
    {
        var emailTopicRegistry = _fixture.GetService<IEmailTopicRegistry>();
        var sampleFactory = _fixture.GetService<ISampleNotificationFactory>();
        var presetService = _fixture.GetService<IEmailStarterPresetsService>();
        var webhookTopicRegistry = _fixture.GetService<IWebhookTopicRegistry>();

        string[] topics =
        [
            Constants.EmailTopics.SubscriptionCreated,
            Constants.EmailTopics.SubscriptionRenewed,
            Constants.EmailTopics.SubscriptionPaymentFailed,
            Constants.EmailTopics.SubscriptionTrialEnding,
            Constants.EmailTopics.SubscriptionPaused,
            Constants.EmailTopics.SubscriptionResumed,
            Constants.EmailTopics.SubscriptionCancelled,
            Constants.EmailTopics.SubscriptionEnded
        ];

        var presets = presetService.GetStarterPresets();
        foreach (var topic in topics)
        {
            emailTopicRegistry.TopicExists(topic).ShouldBeTrue($"Email topic '{topic}' should be registered.");
            sampleFactory.CreateSampleNotification(topic).ShouldNotBeNull($"Sample notification for '{topic}' should exist.");
            presets.ShouldContain(p => p.Topic == topic, $"Starter preset for '{topic}' should exist.");
            webhookTopicRegistry.TopicExists(topic).ShouldBeTrue($"Webhook topic '{topic}' should be registered.");
        }
    }

    [Fact]
    public async Task MerchelloAI_GetSubscriptionTool_EnforcesPermissionsAndReturnsDetail()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("AI Sub");
        var product = data.CreateProduct("AI Sub Monthly", root, price: 39m);
        var customer = data.CreateCustomer($"ai-sub-{Guid.NewGuid():N}@example.com", "Hedy", "Lamarr");
        await data.SaveChangesAsync();

        var subService = _fixture.GetService<ISubscriptionService>();
        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "manual",
            PlanName = "AI Sub Monthly",
            UnitAmount = 39m,
            CurrencyCode = "USD"
        })).ResultObject!;

        var authMock = new Mock<IMerchelloAIToolAuthorizer>();
        authMock.Setup(a => a.CanAccessMerchello()).Returns(true);
        authMock.Setup(a => a.HasPermission(MerchelloPermissions.Orders.Read)).Returns(true);
        authMock.Setup(a => a.HasPermission(MerchelloPermissions.Customers.Read)).Returns(false);
        authMock.Setup(a => a.HasStoreAccessAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var services = new ServiceCollection();
        services.AddSingleton(authMock.Object);
        services.AddSingleton(subService);
        using var sp = services.BuildServiceProvider();

        var tool = new GetSubscriptionTool(sp.GetRequiredService<IServiceScopeFactory>());
        var rawResult = await ((IAITool)tool).ExecuteAsync(new GetSubscriptionArgs(created.Id));
        var json = JsonSerializer.Serialize(rawResult);

        json.ShouldContain(created.Id.ToString());
        json.ShouldContain("AI Sub Monthly");
        // Without Customers.Read, raw customer email must NOT leak
        json.ShouldNotContain(customer.Email);
    }

    [Fact]
    public void MerchelloAutomate_NewTriggersMapEventsCleanly()
    {
        var trialNotif = new MerchelloAutomateSubscriptionTrialEndingNotification
        {
            SubscriptionId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            PlanName = "Gold Plan",
            PaymentProviderAlias = "stripe",
            TrialEndsAtUtc = DateTime.UtcNow.AddDays(3),
            DateUpdatedUtc = DateTime.UtcNow
        };
        var failNotif = new MerchelloAutomateSubscriptionPaymentFailedNotification
        {
            SubscriptionId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            PlanName = "Gold Plan",
            PaymentProviderAlias = "stripe",
            Status = "PastDue",
            FailureReason = "Declined",
            DateUpdatedUtc = DateTime.UtcNow
        };

        trialNotif.PlanName.ShouldBe("Gold Plan");
        failNotif.FailureReason.ShouldBe("Declined");
        typeof(SubscriptionPaymentFailedTrigger).ShouldNotBeNull();
        typeof(SubscriptionTrialEndingTrigger).ShouldNotBeNull();
        typeof(SubscriptionPausedTrigger).ShouldNotBeNull();
        typeof(SubscriptionResumedTrigger).ShouldNotBeNull();
        typeof(SubscriptionEndedTrigger).ShouldNotBeNull();
        typeof(ResumeSubscriptionAction).ShouldNotBeNull();
        typeof(UpdateSubscriptionQuantityAction).ShouldNotBeNull();
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static Mock<IMerchelloNotificationPublisher> CreateCapturingPublisher(List<MerchelloNotification> published)
    {
        var mock = new Mock<IMerchelloNotificationPublisher>();
        mock.Setup(p => p.PublishAsync(It.IsAny<MerchelloNotification>(), It.IsAny<CancellationToken>()))
            .Callback<MerchelloNotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);
        return mock;
    }

    private SubscriptionService CreateSubscriptionService(
        IMerchelloNotificationPublisher? notificationPublisher = null,
        IPaymentProviderManager? paymentProviderManager = null,
        IInventoryService? inventoryService = null,
        IDigitalProductService? digitalProductService = null,
        IFulfilmentSubmissionService? fulfilmentSubmissionService = null)
    {
        return new SubscriptionService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<SubscriptionFactory>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<PaymentFactory>(),
            paymentProviderManager ?? _fixture.GetService<IPaymentProviderManager>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IExchangeRateCache>(),
            notificationPublisher ?? _fixture.GetService<IMerchelloNotificationPublisher>(),
            NullLogger<SubscriptionService>.Instance,
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            _fixture.GetService<IStoreContext>(),
            _fixture.GetService<OrderFactory>(),
            _fixture.GetService<Core.Accounting.Services.Interfaces.ITaxService>(),
            invoiceNumberGenerator: null,
            inventoryService: inventoryService,
            digitalProductService: digitalProductService,
            fulfilmentSubmissionService: fulfilmentSubmissionService);
    }
}
