using System.Net;
using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Catalog;
using Merchello.Automate.Triggers.Inventory;
using Merchello.Core;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Handlers;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Webhooks.Handlers;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;
using MerchelloWebhookService = Merchello.Core.Webhooks.Services.WebhookService;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Shared;

/// <summary>
/// Regression tests for Audit Batch B04 covering SQLite lock isolation around external I/O
/// (S10-01, XB-01, XB-02) and multi-store routing/indexing for background jobs and Automate bridge
/// (S10-03, S12-02, S01-03, S09-07).
/// </summary>
[Collection("Integration Tests")]
public class BatchB04BackgroundJobsAndRoutingTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public BatchB04BackgroundJobsAndRoutingTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task S10_01_EmailService_DeliverAsync_TransientSqliteBusyAfterSend_RetriesPersistenceWithoutDuplicateSend()
    {
        var config = new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "Order Created",
            Topic = Constants.EmailTopics.OrderCreated,
            Enabled = true,
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "{{customer.email}}",
            SubjectExpression = "Order Confirmed"
        };
        var delivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = config.Id,
            Topic = Constants.EmailTopics.OrderCreated,
            TargetUrl = "buyer@example.com",
            EmailRecipients = "buyer@example.com",
            EmailFrom = "store@example.com",
            EmailSubject = "Order Confirmed",
            EmailBody = "<p>Hello</p>",
            Status = OutboundDeliveryStatus.Pending,
            AttemptNumber = 0,
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.EmailConfigurations.Add(config);
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        // Fail ONCE when EmailService executes its post-send UPDATE on merchelloOutboundDeliveries
        var sendCount = 0;
        var faultInterceptor = new OneShotSqliteBusyCommandInterceptor(sql =>
            sendCount > 0 && sql.Contains("merchelloOutboundDeliveries", StringComparison.OrdinalIgnoreCase));
        var interceptedScopeProvider = InterceptedScopeProviderFactory.Create(_fixture, faultInterceptor);

        var emailSenderMock = new Mock<IEmailSender>();
        emailSenderMock.Setup(x => x.CanSendRequiredEmail()).Returns(true);
        emailSenderMock
            .Setup(s => s.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()))
            .Callback(() => sendCount++)
            .Returns(Task.CompletedTask);

        var configServiceMock = new Mock<IEmailConfigurationService>();
        configServiceMock
            .Setup(c => c.GetByIdAsync(config.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);

        var emailService = new EmailService(
            interceptedScopeProvider,
            configServiceMock.Object,
            new Mock<IEmailTokenResolver>().Object,
            new Mock<IEmailAttachmentResolver>().Object,
            new Mock<IEmailAttachmentStorageService>().Object,
            new Mock<IEmailTemplateRenderer>().Object,
            emailSenderMock.Object,
            new Mock<ISampleNotificationFactory>().Object,
            Options.Create(new EmailSettings()),
            Options.Create(new MerchelloSettings()),
            NullLogger<EmailService>.Instance);

        await emailService.DeliverAsync(delivery.Id, CancellationToken.None);

        faultInterceptor.FaultsInjected.ShouldBe(1);
        sendCount.ShouldBe(1);

        await using var verifyDb = _fixture.CreateDbContext();
        var persisted = await verifyDb.OutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == delivery.Id);
        persisted.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        persisted.DateCompleted.ShouldNotBeNull();
    }

    [Fact]
    public async Task S10_01_EmailService_ProcessPendingRetriesAsync_IsolatesPerItemFailure()
    {
        var config = new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "Order Created",
            Topic = Constants.EmailTopics.OrderCreated,
            Enabled = true,
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "{{customer.email}}",
            SubjectExpression = "Order Confirmed"
        };
        var failingDelivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = config.Id,
            Topic = Constants.EmailTopics.OrderCreated,
            TargetUrl = "fail@example.com",
            EmailRecipients = "fail@example.com",
            EmailFrom = "store@example.com",
            EmailSubject = "Fail First",
            EmailBody = "<p>Fail</p>",
            Status = OutboundDeliveryStatus.Pending,
            DateCreated = DateTime.UtcNow.AddMinutes(-2)
        };
        var okDelivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = config.Id,
            Topic = Constants.EmailTopics.OrderCreated,
            TargetUrl = "ok@example.com",
            EmailRecipients = "ok@example.com",
            EmailFrom = "store@example.com",
            EmailSubject = "Succeed Second",
            EmailBody = "<p>Ok</p>",
            Status = OutboundDeliveryStatus.Pending,
            DateCreated = DateTime.UtcNow.AddMinutes(-1)
        };
        _fixture.DbContext.EmailConfigurations.Add(config);
        _fixture.DbContext.OutboundDeliveries.AddRange(failingDelivery, okDelivery);
        await _fixture.DbContext.SaveChangesAsync();

        var sentRecipients = new List<string>();
        var emailSenderMock = new Mock<IEmailSender>();
        emailSenderMock.Setup(x => x.CanSendRequiredEmail()).Returns(true);
        emailSenderMock
            .Setup(s => s.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()))
            .Returns((EmailMessage msg, string _, bool _, TimeSpan? _) =>
            {
                var to = msg.To?.FirstOrDefault() ?? string.Empty;
                if (to == "fail@example.com")
                {
                    throw new InvalidOperationException("Simulated SMTP outage for item 1");
                }

                sentRecipients.Add(to);
                return Task.CompletedTask;
            });

        var configServiceMock = new Mock<IEmailConfigurationService>();
        configServiceMock
            .Setup(c => c.GetByIdAsync(config.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);

        var emailService = new EmailService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            configServiceMock.Object,
            new Mock<IEmailTokenResolver>().Object,
            new Mock<IEmailAttachmentResolver>().Object,
            new Mock<IEmailAttachmentStorageService>().Object,
            new Mock<IEmailTemplateRenderer>().Object,
            emailSenderMock.Object,
            new Mock<ISampleNotificationFactory>().Object,
            Options.Create(new EmailSettings()),
            Options.Create(new MerchelloSettings()),
            NullLogger<EmailService>.Instance);

        await emailService.ProcessPendingRetriesAsync(CancellationToken.None);

        sentRecipients.ShouldBe(["ok@example.com"]);
        await using var verifyDb = _fixture.CreateDbContext();
        var second = await verifyDb.OutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == okDelivery.Id);
        second.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
    }

    [Fact]
    public async Task S10_01_WebhookService_PersistDeliveryResult_TransientSqliteBusy_RetriesWithoutDuplicatePost()
    {
        var subscription = new WebhookSubscription
        {
            Id = Guid.NewGuid(),
            Name = "Order Hook",
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = "https://hooks.example.test/orders",
            Secret = "whsec_test_1234567890",
            IsActive = true
        };
        var delivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Webhook,
            ConfigurationId = subscription.Id,
            Topic = subscription.Topic,
            TargetUrl = subscription.TargetUrl,
            RequestBody = """{"orderId":"123"}""",
            RequestHeaders = "{}",
            Status = OutboundDeliveryStatus.Pending,
            AttemptNumber = 0,
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.WebhookSubscriptions.Add(subscription);
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        var faultInterceptor = new OneShotSqliteBusyInterceptor(ctx =>
            ctx.ChangeTracker.Entries<OutboundDelivery>()
                .Any(e => e.Entity.Id == delivery.Id && e.Entity.Status == OutboundDeliveryStatus.Succeeded));
        var interceptedScopeProvider = InterceptedScopeProviderFactory.Create(_fixture, faultInterceptor);

        var postCount = 0;
        var dispatcherMock = new Mock<IWebhookDispatcher>();
        dispatcherMock
            .Setup(d => d.SendAsync(It.IsAny<OutboundDelivery>(), It.IsAny<WebhookSubscription>(), It.IsAny<CancellationToken>()))
            .Callback(() => postCount++)
            .ReturnsAsync(new OutboundDeliveryResult
            {
                Success = true,
                StatusCode = (int)HttpStatusCode.OK,
                ResponseBody = "ok",
                DurationMs = 15
            });

        var webhookService = new MerchelloWebhookService(
            interceptedScopeProvider,
            _fixture.GetService<IWebhookTopicRegistry>(),
            dispatcherMock.Object,
            Options.Create(new WebhookSettings()),
            NullLogger<MerchelloWebhookService>.Instance);

        var result = await webhookService.DeliverAsync(delivery.Id, CancellationToken.None);

        result.Success.ShouldBeTrue();
        faultInterceptor.FaultsInjected.ShouldBe(1);
        postCount.ShouldBe(1);

        await using var verifyDb = _fixture.CreateDbContext();
        var persisted = await verifyDb.OutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == delivery.Id);
        persisted.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
    }

    [Fact]
    public async Task XB_01_InvoiceReminderService_PersistsTrackingBeforePublish_AndRetriesSqliteLockWithoutDuplicateNotification()
    {
        var builder = _fixture.CreateDataBuilder();
        var now = DateTime.UtcNow;

        var dueSoon = builder.CreateInvoice(customerEmail: "soon@example.com", total: 100m);
        dueSoon.InvoiceNumber = "INV-XB01-SOON";
        dueSoon.DueDate = now.AddDays(3);

        var overdue = builder.CreateInvoice(customerEmail: "overdue@example.com", total: 150m);
        overdue.InvoiceNumber = "INV-XB01-OVERDUE";
        overdue.DueDate = now.AddDays(-5);
        await builder.SaveChangesAsync();

        // Fail ONCE when saving the due-soon invoice ExtendedData
        var faultInterceptor = new OneShotSqliteBusyInterceptor(ctx =>
            ctx.ChangeTracker.Entries<Invoice>().Any(e => e.Entity.Id == dueSoon.Id));
        var interceptedScopeProvider = InterceptedScopeProviderFactory.Create(_fixture, faultInterceptor);

        var dueSoonPublished = 0;
        var overduePublished = 0;
        var dueSoonPersistedBeforePublish = false;
        var overduePersistedBeforePublish = false;

        var notifierMock = new Mock<IMerchelloNotificationPublisher>();
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<InvoiceReminderNotification>(), It.IsAny<CancellationToken>()))
            .Returns<InvoiceReminderNotification, CancellationToken>(async (n, _) =>
            {
                dueSoonPublished++;
                await using var checkDb = _fixture.CreateDbContext();
                var row = await checkDb.Invoices.AsNoTracking().SingleAsync(i => i.Id == n.Invoice.Id);
                dueSoonPersistedBeforePublish = row.ExtendedData.ContainsKey("InvoiceReminder:LastSent");
            });
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<InvoiceOverdueNotification>(), It.IsAny<CancellationToken>()))
            .Returns<InvoiceOverdueNotification, CancellationToken>(async (n, _) =>
            {
                overduePublished++;
                await using var checkDb = _fixture.CreateDbContext();
                var row = await checkDb.Invoices.AsNoTracking().SingleAsync(i => i.Id == n.Invoice.Id);
                overduePersistedBeforePublish = row.ExtendedData.ContainsKey("InvoiceReminder:OverdueCount");
            });

        var reminderService = new InvoiceReminderService(
            interceptedScopeProvider,
            _fixture.GetService<IPaymentService>(),
            notifierMock.Object,
            NullLogger<InvoiceReminderService>.Instance);

        var result = await reminderService.ProcessRemindersAsync(new InvoiceReminderSettings
        {
            ReminderDaysBeforeDue = 7,
            OverdueReminderIntervalDays = 7,
            MaxOverdueReminders = 3
        });

        faultInterceptor.FaultsInjected.ShouldBe(1);
        result.DueSoonRemindersSent.ShouldBe(1);
        result.OverdueRemindersSent.ShouldBe(1);
        dueSoonPublished.ShouldBe(1);
        overduePublished.ShouldBe(1);
        dueSoonPersistedBeforePublish.ShouldBeTrue();
        overduePersistedBeforePublish.ShouldBeTrue();
    }

    [Fact]
    public async Task XB_02_AbandonedCheckout_MarkRecoveryEmailSentRetriesSqliteLock_AndJobIsolatesStepFailures()
    {
        var checkout = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            Email = "recover@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-3),
            RecoveryEmailsSent = 0,
            BasketTotal = 80m,
            CurrencyCode = "USD",
            CurrencySymbol = "$"
        };
        _fixture.DbContext.AbandonedCheckouts.Add(checkout);
        await _fixture.DbContext.SaveChangesAsync();

        var faultInterceptor = new OneShotSqliteBusyInterceptor(ctx =>
            ctx.ChangeTracker.Entries<AbandonedCheckout>()
                .Any(e => e.Entity.Id == checkout.Id && e.Entity.RecoveryEmailsSent == 1));
        var interceptedScopeProvider = InterceptedScopeProviderFactory.Create(_fixture, faultInterceptor);

        var service = new AbandonedCheckoutService(
            interceptedScopeProvider,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Options.Create(new AbandonedCheckoutSettings()),
            Options.Create(new MerchelloSettings()),
            NullLogger<AbandonedCheckoutService>.Instance);

        var marked = await service.MarkRecoveryEmailSentAsync(checkout.Id, DateTime.UtcNow, CancellationToken.None);
        marked.ShouldBeTrue();
        faultInterceptor.FaultsInjected.ShouldBe(1);

        await using (var verifyDb = _fixture.CreateDbContext())
        {
            var updated = await verifyDb.AbandonedCheckouts.AsNoTracking().SingleAsync(a => a.Id == checkout.Id);
            updated.RecoveryEmailsSent.ShouldBe(1);
            updated.LastRecoveryEmailSentUtc.ShouldNotBeNull();
        }

        // Now verify AbandonedCheckoutDetectionJob isolates step 3 failure so step 2 is NOT replayed by MultiStoreBackgroundJobHelper
        var recoveryCalls = 0;
        var mockAbandonedService = new Mock<IAbandonedCheckoutService>();
        mockAbandonedService
            .Setup(s => s.DetectAbandonedCheckoutsAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mockAbandonedService
            .Setup(s => s.SendScheduledRecoveryEmailsAsync(It.IsAny<CancellationToken>()))
            .Callback(() => recoveryCalls++)
            .Returns(Task.CompletedTask);
        mockAbandonedService
            .Setup(s => s.ExpireOldRecoveriesAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SqliteException("SQLite Error 5: 'database is locked'.", 5));

        var runtime = new MerchelloStoreRuntimeSettings();
        runtime.AbandonedCheckout.Enabled = true;
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(runtime);

        var services = new ServiceCollection();
        services.AddSingleton(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>());
        services.AddSingleton(storeSettingsMock.Object);
        services.AddScoped(_ => mockAbandonedService.Object);
        services.AddScoped(_ => _fixture.GetService<IStoreContext>());
        using var sp = services.BuildServiceProvider();

        var seedState = new Mock<ISeedDataInstallationState>();
        seedState.SetupGet(s => s.IsInstalling).Returns(false);

        var job = new AbandonedCheckoutDetectionJob(
            sp.GetRequiredService<IServiceScopeFactory>(),
            seedState.Object,
            Options.Create(new AbandonedCheckoutSettings()),
            new Mock<IRuntimeState>().Object,
            NullLogger<AbandonedCheckoutDetectionJob>.Instance,
            new Mock<IServerRoleAccessor>().Object);

        await job.RunDetectionCycleAsync(TimeSpan.FromHours(1), TimeSpan.FromDays(30), CancellationToken.None);

        recoveryCalls.ShouldBe(1);
    }

    [Fact]
    public async Task S10_03_S01_03_S09_07_ProductPublishingScheduleJob_MultiStoreDispatch_NotReadyFilter_AndDueActiveIndexing()
    {
        // S01-03: IsDatabaseNotReadyException filter
        ProductPublishingScheduleJob.IsDatabaseNotReadyException(
            new SqliteException("SQLite Error 1: 'no such table: merchelloProductRoots'.", 1)).ShouldBeTrue();
        ProductPublishingScheduleJob.IsDatabaseNotReadyException(
            new InvalidOperationException("Invalid object name 'merchelloProductRoots'.")).ShouldBeTrue();
        ProductPublishingScheduleJob.IsDatabaseNotReadyException(
            new InvalidOperationException("Unrelated failure")).ShouldBeFalse();

        // Seed 3 active stores: Default (unrestricted), Store B (restricted + assigned), Store C (restricted + unassigned)
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var defaultStore = await EnsureDefaultStoreAsync();

        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-b04",
            DisplayName = "Store B"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;

        var storeCRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-c-b04",
            DisplayName = "Store C"
        });
        storeCRes.Success.ShouldBeTrue();
        var storeC = storeCRes.ResultObject!;

        await using (var db = _fixture.CreateDbContext())
        {
            var sb = await db.MerchelloStores.SingleAsync(s => s.Id == storeB.Id);
            sb.RestrictCatalogToAssignedProducts = true;
            var sc = await db.MerchelloStores.SingleAsync(s => s.Id == storeC.Id);
            sc.RestrictCatalogToAssignedProducts = true;
            await db.SaveChangesAsync();
        }

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Physical", "physical");

        var draftRoot = builder.CreateProductRoot("Scheduled Draft", taxGroup, productType);
        draftRoot.Status = ProductStatus.Draft;
        draftRoot.PublishAtUtc = DateTime.UtcNow.AddMinutes(-5);
        builder.CreateProduct("SKU-DRAFT-B04", draftRoot, 25m);

        // S09-07: Active product whose future PublishAtUtc has now passed
        var dueActiveRoot = builder.CreateProductRoot("Scheduled Active", taxGroup, productType);
        dueActiveRoot.Status = ProductStatus.Active;
        dueActiveRoot.PublishAtUtc = DateTime.UtcNow.AddMinutes(-2);
        builder.CreateProduct("SKU-ACTIVE-B04", dueActiveRoot, 30m);

        await builder.SaveChangesAsync();

        // Assign draftRoot only to Store B (not Store C)
        _fixture.DbContext.MerchelloStoreProducts.Add(new MerchelloStoreProduct
        {
            StoreId = storeB.Id,
            ProductRootId = draftRoot.Id
        });

        // Create GUID-stamped product.updated webhook subscriptions on all 3 stores
        var subDefault = new WebhookSubscription
        {
            Id = Guid.NewGuid(),
            StoreId = defaultStore.Id,
            Name = "Default Product Hook",
            Topic = Constants.WebhookTopics.ProductUpdated,
            TargetUrl = "https://default.example.test/hook",
            Secret = "whsec_default_123456",
            IsActive = true
        };
        var subStoreB = new WebhookSubscription
        {
            Id = Guid.NewGuid(),
            StoreId = storeB.Id,
            Name = "Store B Product Hook",
            Topic = Constants.WebhookTopics.ProductUpdated,
            TargetUrl = "https://storeb.example.test/hook",
            Secret = "whsec_storeb_123456",
            IsActive = true
        };
        var subStoreC = new WebhookSubscription
        {
            Id = Guid.NewGuid(),
            StoreId = storeC.Id,
            Name = "Store C Product Hook",
            Topic = Constants.WebhookTopics.ProductUpdated,
            TargetUrl = "https://storec.example.test/hook",
            Secret = "whsec_storec_123456",
            IsActive = true
        };
        _fixture.DbContext.WebhookSubscriptions.AddRange(subDefault, subStoreB, subStoreC);
        await _fixture.DbContext.SaveChangesAsync();

        var storeContext = _fixture.GetService<IStoreContext>();
        var webhookHandler = _fixture.GetService<WebhookNotificationHandler>();
        var observedNotificationStoreIds = new List<Guid>();
        var indexedIds = new List<Guid>();

        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishAsync(It.IsAny<ProductSavedNotification>(), It.IsAny<CancellationToken>()))
            .Returns<ProductSavedNotification, CancellationToken>(async (n, ct) =>
            {
                observedNotificationStoreIds.Add(storeContext.CurrentStoreId);
                await webhookHandler.HandleAsync(n, ct);
            });

        var searchMock = new Mock<IProductSearchService>();
        searchMock
            .Setup(s => s.IndexProductAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, CancellationToken>((id, _) => indexedIds.Add(id))
            .Returns(Task.CompletedTask);

        var services = new ServiceCollection();
        services.AddSingleton(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>());
        services.AddSingleton(publisherMock.Object);
        services.AddSingleton(searchMock.Object);
        services.AddSingleton(storeContext);
        using var sp = services.BuildServiceProvider();

        var seedState = new Mock<ISeedDataInstallationState>();
        seedState.SetupGet(s => s.IsInstalling).Returns(false);
        var serverRole = new Mock<IServerRoleAccessor>();
        serverRole.SetupGet(r => r.CurrentServerRole).Returns(ServerRole.Single);

        var job = new ProductPublishingScheduleJob(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new Mock<IRuntimeState>().Object,
            serverRole.Object,
            seedState.Object,
            NullLogger<ProductPublishingScheduleJob>.Instance);

        var transitioned = await job.ProcessScheduledTransitionsAsync(CancellationToken.None);
        transitioned.ShouldBe(1);

        // S10-03: Published once for Default Store and once for Store B, never for unassigned restricted Store C
        observedNotificationStoreIds.ShouldBe([defaultStore.Id, storeB.Id], ignoreOrder: true);

        await using (var verifyDb = _fixture.CreateDbContext())
        {
            var queuedConfigIds = await verifyDb.OutboundDeliveries
                .AsNoTracking()
                .Where(d => d.DeliveryType == OutboundDeliveryType.Webhook && d.Topic == Constants.WebhookTopics.ProductUpdated)
                .Select(d => d.ConfigurationId)
                .ToListAsync();

            queuedConfigIds.ShouldContain(subDefault.Id);
            queuedConfigIds.ShouldContain(subStoreB.Id);
            queuedConfigIds.ShouldNotContain(subStoreC.Id);
        }

        // S09-07: Transitioned root and due Active product are indexed on pass 1 and neither is re-indexed on pass 2
        indexedIds.ShouldBe([draftRoot.Id, dueActiveRoot.Id], ignoreOrder: true);
        await job.ProcessScheduledTransitionsAsync(CancellationToken.None);
        indexedIds.Count.ShouldBe(2);

        // S10-03 / XB-04 part 3: EmailNotificationHandler resolves Default Store when ambient CurrentStoreId == Guid.Empty
        var defaultEmailConfig = new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            StoreId = defaultStore.Id,
            Name = "Default Customer Welcome",
            Topic = Constants.EmailTopics.CustomerCreated,
            Enabled = true,
            TemplatePath = "Welcome.cshtml",
            ToExpression = "{{customer.email}}",
            SubjectExpression = "Welcome"
        };
        _fixture.DbContext.EmailConfigurations.Add(defaultEmailConfig);
        await _fixture.DbContext.SaveChangesAsync();

        var emailConfigServiceMock = new Mock<IEmailConfigurationService>();
        var resolvedEmailStoreId = Guid.Empty;
        emailConfigServiceMock
            .Setup(c => c.GetEnabledByTopicAsync(Constants.EmailTopics.CustomerCreated, It.IsAny<CancellationToken>()))
            .Returns<string, CancellationToken>((_, _) =>
            {
                resolvedEmailStoreId = storeContext.CurrentStoreId;
                return Task.FromResult<IReadOnlyList<EmailConfiguration>>([defaultEmailConfig]);
            });

        var emailServiceMock = new Mock<IEmailService>();
        emailServiceMock
            .Setup(e => e.QueueDeliveryAsync(
                It.IsAny<EmailConfiguration>(),
                It.IsAny<CustomerCreatedNotification>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OutboundDelivery { Id = Guid.NewGuid() });

        var emailHandler = new EmailNotificationHandler(
            emailConfigServiceMock.Object,
            emailServiceMock.Object,
            Options.Create(new EmailSettings()),
            NullLogger<EmailNotificationHandler>.Instance,
            storeContext: storeContext,
            multiStoreService: multiStoreService);

        storeContext.CurrentStoreId.ShouldBe(Guid.Empty);
        var customer = builder.CreateCustomer("welcome@example.com");
        await emailHandler.HandleAsync(new CustomerCreatedNotification(customer), CancellationToken.None);
        resolvedEmailStoreId.ShouldBe(defaultStore.Id);
    }

    [Fact]
    public async Task S12_02_AutomateBridge_ResolvesOwningStoresForGlobalCatalogAndInventoryNotifications_AndIncludesStoreIdInKeys()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var defaultStore = await EnsureDefaultStoreAsync();

        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "auto-b",
            DisplayName = "Automate B"
        })).ResultObject!;
        var storeC = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "auto-c",
            DisplayName = "Automate C"
        })).ResultObject!;

        await using (var db = _fixture.CreateDbContext())
        {
            var sb = await db.MerchelloStores.SingleAsync(s => s.Id == storeB.Id);
            sb.RestrictCatalogToAssignedProducts = true;
            sb.RestrictWarehousesToAssigned = true;
            var sc = await db.MerchelloStores.SingleAsync(s => s.Id == storeC.Id);
            sc.RestrictCatalogToAssignedProducts = true;
            sc.RestrictWarehousesToAssigned = true;
            await db.SaveChangesAsync();
        }

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH");
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Physical", "physical");
        var root = builder.CreateProductRoot("MultiStore Widget", taxGroup, productType);
        var product = builder.CreateProduct("SKU-AUTO-B04", root, 49m);
        await builder.SaveChangesAsync();

        // Assign product and warehouse to Store B only (not Store C)
        _fixture.DbContext.MerchelloStoreProducts.Add(new MerchelloStoreProduct
        {
            StoreId = storeB.Id,
            ProductRootId = root.Id
        });
        _fixture.DbContext.MerchelloStoreWarehouses.Add(new MerchelloStoreWarehouse
        {
            StoreId = storeB.Id,
            WarehouseId = warehouse.Id
        });
        await _fixture.DbContext.SaveChangesAsync();

        var publishedProductStores = new List<Guid?>();
        var publishedStockStores = new List<Guid?>();

        var eventAggregatorMock = new Mock<IEventAggregator>();
        eventAggregatorMock
            .Setup(e => e.PublishAsync(It.IsAny<MerchelloAutomateProductSavedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<MerchelloAutomateProductSavedNotification, CancellationToken>((n, _) => publishedProductStores.Add(n.StoreId))
            .Returns(Task.CompletedTask);
        eventAggregatorMock
            .Setup(e => e.PublishAsync(It.IsAny<MerchelloAutomateStockAdjustedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<MerchelloAutomateStockAdjustedNotification, CancellationToken>((n, _) => publishedStockStores.Add(n.StoreId))
            .Returns(Task.CompletedTask);

        var optionsMonitorMock = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        optionsMonitorMock.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var bridge = new MerchelloAutomateNotificationBridgeHandler(
            eventAggregatorMock.Object,
            _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            optionsMonitorMock.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance);

        await bridge.HandleAsync(new ProductSavedNotification(root), CancellationToken.None);
        await bridge.HandleAsync(
            new StockAdjustedNotification(product.Id, warehouse.Id, 10, 5, "Restock audit"),
            CancellationToken.None);

        publishedProductStores.ShouldBe([defaultStore.Id, storeB.Id], ignoreOrder: true);
        publishedStockStores.ShouldBe([defaultStore.Id, storeB.Id], ignoreOrder: true);

        // Verify trigger idempotency keys differentiate stores
        var infra = new TriggerInfrastructure(new Mock<IEditableModelResolver>().Object);
        var occurred = DateTime.UtcNow;

        var savedTrigger = new ProductSavedTrigger(infra);
        var savedA = savedTrigger.MapEvent(new MerchelloAutomateProductSavedNotification
        {
            ProductRootId = root.Id,
            RootName = root.RootName,
            OccurredAtUtc = occurred,
            StoreId = defaultStore.Id
        }).Single();
        var savedB = savedTrigger.MapEvent(new MerchelloAutomateProductSavedNotification
        {
            ProductRootId = root.Id,
            RootName = root.RootName,
            OccurredAtUtc = occurred,
            StoreId = storeB.Id
        }).Single();
        savedA.IdempotencyKey.ShouldNotBe(savedB.IdempotencyKey);

        var createdTrigger = new ProductCreatedTrigger(infra);
        var createdA = createdTrigger.MapEvent(new MerchelloAutomateProductCreatedNotification
        {
            ProductRootId = root.Id,
            RootName = root.RootName,
            OccurredAtUtc = occurred,
            StoreId = defaultStore.Id
        }).Single();
        var createdB = createdTrigger.MapEvent(new MerchelloAutomateProductCreatedNotification
        {
            ProductRootId = root.Id,
            RootName = root.RootName,
            OccurredAtUtc = occurred,
            StoreId = storeB.Id
        }).Single();
        createdA.IdempotencyKey.ShouldNotBe(createdB.IdempotencyKey);

        var lowStockTrigger = new LowStockTrigger(infra);
        var lowA = lowStockTrigger.MapEvent(new MerchelloAutomateLowStockNotification
        {
            ProductId = product.Id,
            WarehouseId = warehouse.Id,
            CurrentStock = 2,
            Threshold = 5,
            OccurredAtUtc = occurred,
            StoreId = defaultStore.Id
        }).Single();
        var lowB = lowStockTrigger.MapEvent(new MerchelloAutomateLowStockNotification
        {
            ProductId = product.Id,
            WarehouseId = warehouse.Id,
            CurrentStock = 2,
            Threshold = 5,
            OccurredAtUtc = occurred,
            StoreId = storeB.Id
        }).Single();
        lowA.IdempotencyKey.ShouldNotBe(lowB.IdempotencyKey);

        var adjustedTrigger = new StockAdjustedTrigger(infra);
        var adjA = adjustedTrigger.MapEvent(new MerchelloAutomateStockAdjustedNotification
        {
            ProductId = product.Id,
            WarehouseId = warehouse.Id,
            PreviousStock = 10,
            NewStock = 5,
            Direction = "decrease",
            OccurredAtUtc = occurred,
            StoreId = defaultStore.Id
        }).Single();
        var adjB = adjustedTrigger.MapEvent(new MerchelloAutomateStockAdjustedNotification
        {
            ProductId = product.Id,
            WarehouseId = warehouse.Id,
            PreviousStock = 10,
            NewStock = 5,
            Direction = "decrease",
            OccurredAtUtc = occurred,
            StoreId = storeB.Id
        }).Single();
        adjA.IdempotencyKey.ShouldNotBe(adjB.IdempotencyKey);
    }

    private async Task<MerchelloStore> EnsureDefaultStoreAsync()
    {
        var existing = await _fixture.DbContext.MerchelloStores
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.IsDefault);
        if (existing != null)
        {
            return existing;
        }

        var defaultStore = new MerchelloStore
        {
            Id = Guid.NewGuid(),
            StoreKey = "default",
            DisplayName = "Default Store",
            IsDefault = true,
            IsActive = true,
            SortOrder = 0
        };
        _fixture.DbContext.MerchelloStores.Add(defaultStore);
        await _fixture.DbContext.SaveChangesAsync();
        return defaultStore;
    }

    private sealed class OneShotSqliteBusyInterceptor(Func<DbContext, bool> shouldFault) : SaveChangesInterceptor
    {
        public int FaultsInjected { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (FaultsInjected == 0 && eventData.Context != null && shouldFault(eventData.Context))
            {
                FaultsInjected++;
                throw new SqliteException("SQLite Error 5: 'database is locked'.", 5);
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class OneShotSqliteBusyCommandInterceptor(Func<string, bool> shouldFault) : DbCommandInterceptor
    {
        public int FaultsInjected { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (FaultsInjected == 0 && shouldFault(command.CommandText))
            {
                FaultsInjected++;
                throw new SqliteException("SQLite Error 5: 'database is locked'.", 5);
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (FaultsInjected == 0 && shouldFault(command.CommandText))
            {
                FaultsInjected++;
                throw new SqliteException("SQLite Error 5: 'database is locked'.", 5);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
