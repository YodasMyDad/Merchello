using Merchello.Core;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Handlers;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Models;
using Merchello.Routing;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Email;

[Collection("Integration Tests")]
public class AuditBatchB15StoreContextEmailWebhookAndConsentTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB15StoreContextEmailWebhookAndConsentTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    // =========================================================================
    // S10-02: StoreContext.BeginScope is purely AsyncLocal & never mutates _requestState
    // =========================================================================

    [Fact]
    public async Task S10_02_StoreContext_ConcurrentOverlappingBeginScope_NeverCorruptsRequestAllowedStoreIds()
    {
        var storeA = Guid.NewGuid();
        var storeB = Guid.NewGuid();
        var storeC = Guid.NewGuid();

        var storeContext = new StoreContext();
        storeContext.SetStore(storeA, "store-a", isDefaultStore: false, isMultiStoreActive: true, isAllStoresScope: true);
        storeContext.SetAllowedStores([storeA], includesDefaultStore: false);

        var worker1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker1DisposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker1Disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker2DisposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task worker1;
        Task worker2;
        using (ExecutionContext.SuppressFlow())
        {
            worker1 = Task.Run(async () =>
            {
                using (storeContext.BeginScope(storeB, "store-b", isDefaultStore: false, isMultiStoreActive: true))
                {
                    storeContext.CurrentStoreId.ShouldBe(storeB);
                    worker1Entered.SetResult();
                    await worker1DisposeGate.Task;
                }

                worker1Disposed.SetResult();
            });

            worker2 = Task.Run(async () =>
            {
                await worker1Entered.Task;
                using (storeContext.BeginScope(storeC, "store-c", isDefaultStore: false, isMultiStoreActive: true))
                {
                    storeContext.CurrentStoreId.ShouldBe(storeC);
                    worker2Entered.SetResult();
                    await worker2DisposeGate.Task;
                }
            });
        }

        await worker2Entered.Task;

        // While both workers are inside BeginScope, caller's request state & AllowedStoreIds must be untouched
        var midFilter = storeContext.GetScopeFilter();
        storeContext.IsAllStoresScope.ShouldBeTrue();
        midFilter.AllowedStoreIds.ShouldNotBeNull();
        midFilter.AllowedStoreIds!.ShouldContain(storeA);
        midFilter.AllowedStoreIds!.Count.ShouldBe(1);

        // Dispose Worker 1 BEFORE Worker 2 (out-of-order restoration)
        worker1DisposeGate.SetResult();
        await worker1Disposed.Task;
        worker2DisposeGate.SetResult();
        await Task.WhenAll(worker1, worker2);

        // After out-of-order disposal, caller's request state & AllowedStoreIds must remain intact
        var afterFilter = storeContext.GetScopeFilter();
        storeContext.IsAllStoresScope.ShouldBeTrue();
        afterFilter.AllowedStoreIds.ShouldNotBeNull();
        afterFilter.AllowedStoreIds!.ShouldContain(storeA);
        afterFilter.AllowedStoreIds!.Count.ShouldBe(1);
    }

    [Fact]
    public async Task S10_02_EmailService_TryDeliverInlineAsync_TimeoutDoesNotCorruptCallerStoreContextOrFailOnDisposedScope()
    {
        var storeA = Guid.NewGuid();
        var configId = Guid.NewGuid();
        var deliveryId = Guid.NewGuid();

        await using (var db = _fixture.CreateDbContext())
        {
            db.EmailConfigurations.Add(new EmailConfiguration
            {
                Id = configId,
                Name = "Slow SMTP Config",
                Topic = Constants.EmailTopics.OrderCreated,
                TemplatePath = "OrderConfirmation.cshtml",
                ToExpression = "buyer@example.com",
                SubjectExpression = "Order Confirmation",
                Enabled = true
            });
            db.OutboundDeliveries.Add(new OutboundDelivery
            {
                Id = deliveryId,
                DeliveryType = OutboundDeliveryType.Email,
                ConfigurationId = configId,
                Topic = Constants.EmailTopics.OrderCreated,
                Status = OutboundDeliveryStatus.Pending,
                EmailRecipients = "buyer@example.com",
                EmailSubject = "Order Confirmation",
                EmailFrom = "store@example.com",
                EmailBody = "<p>Hello</p>",
                DateCreated = DateTime.UtcNow,
                ExtendedData = new Dictionary<string, object>()
            });
            await db.SaveChangesAsync();
        }

        var sendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSendCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = new ServiceCollection();
        services.AddSingleton(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>());
        services.AddSingleton(_fixture.GetService<IEmailConfigurationService>());
        services.AddSingleton(_fixture.GetService<IEmailTokenResolver>());
        services.AddSingleton(_fixture.GetService<IEmailAttachmentResolver>());
        services.AddSingleton(_fixture.GetService<IEmailAttachmentStorageService>());
        services.AddSingleton(_fixture.GetService<IEmailTemplateRenderer>());
        services.AddSingleton(_fixture.GetService<ISampleNotificationFactory>());
        services.AddSingleton(Options.Create(new EmailSettings()));
        services.AddSingleton(Options.Create(new MerchelloSettings()));
        services.AddSingleton(NullLogger<EmailService>.Instance);
        services.AddSingleton<Microsoft.Extensions.Logging.ILogger<EmailService>>(NullLogger<EmailService>.Instance);
        services.AddScoped<IStoreContext, StoreContext>();
        services.AddScoped<IEmailSender>(_ => new ScopedDisposableDelayedEmailSender(sendStarted, allowSendCompletion, sendFinished));
        services.AddScoped<IEmailService, EmailService>();

        await using var provider = services.BuildServiceProvider();

        bool inlineResult;
        using (var callerScope = provider.CreateScope())
        {
            var callerStoreContext = callerScope.ServiceProvider.GetRequiredService<IStoreContext>();
            callerStoreContext.SetStore(storeA, "store-a", isDefaultStore: false, isMultiStoreActive: true, isAllStoresScope: true);
            callerStoreContext.SetAllowedStores([storeA], includesDefaultStore: false);

            var callerEmailService = (EmailService)callerScope.ServiceProvider.GetRequiredService<IEmailService>();
            callerEmailService.InlineDeliveryTimeout = TimeSpan.FromMilliseconds(50);

            inlineResult = await callerEmailService.TryDeliverInlineAsync(deliveryId);
            inlineResult.ShouldBeFalse();

            // Caller's StoreContext must not have been mutated by the detached worker
            var filterAfterTimeout = callerStoreContext.GetScopeFilter();
            callerStoreContext.IsAllStoresScope.ShouldBeTrue();
            filterAfterTimeout.AllowedStoreIds.ShouldNotBeNull();
            filterAfterTimeout.AllowedStoreIds!.ShouldContain(storeA);
        }
        // Caller DI scope is now DISPOSED while the detached delivery worker is still waiting on SMTP!

        await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        allowSendCompletion.SetResult();
        await sendFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Wait briefly for detached worker to persist Succeeded status in DB
        OutboundDeliveryStatus finalStatus = OutboundDeliveryStatus.Pending;
        for (var i = 0; i < 40; i++)
        {
            await using var verifyDb = _fixture.CreateDbContext();
            finalStatus = await verifyDb.OutboundDeliveries.AsNoTracking()
                .Where(d => d.Id == deliveryId)
                .Select(d => d.Status)
                .SingleAsync();
            if (finalStatus == OutboundDeliveryStatus.Succeeded)
            {
                break;
            }

            await Task.Delay(50);
        }

        finalStatus.ShouldBe(OutboundDeliveryStatus.Succeeded);
    }

    // =========================================================================
    // S10-03 & S04-05: Central opt-out, RequireMarketingConsent, live opt-out & anonymization gates
    // =========================================================================

    [Fact]
    public async Task S10_03_EmailNotificationHandler_SuppressesAllCheckoutAbandonedTopics_WhenUnsubscribedOptedOutOrAnonymized()
    {
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                AbandonedCheckout = new AbandonedCheckoutSettings
                {
                    Enabled = true,
                    RequireMarketingConsent = true
                }
            });

        var abandonedService = new AbandonedCheckoutService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            Options.Create(new AbandonedCheckoutSettings { Enabled = true, RequireMarketingConsent = true }),
            Options.Create(new MerchelloSettings()),
            NullLogger<AbandonedCheckoutService>.Instance,
            storeSettingsService: storeSettingsMock.Object);

        var configAbandoned = new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "Immediate Abandoned",
            Topic = Constants.EmailTopics.CheckoutAbandoned,
            TemplatePath = "AbandonedCheckout.cshtml",
            ToExpression = "{{checkout.customerEmail}}",
            SubjectExpression = "Come back",
            Enabled = true
        };
        var configFirst = new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "First Recovery",
            Topic = Constants.EmailTopics.CheckoutAbandonedFirst,
            TemplatePath = "AbandonedCheckout.cshtml",
            ToExpression = "{{checkout.customerEmail}}",
            SubjectExpression = "Come back 1",
            Enabled = true
        };

        var configServiceMock = new Mock<IEmailConfigurationService>();
        configServiceMock
            .Setup(c => c.GetEnabledByTopicAsync(Constants.EmailTopics.CheckoutAbandoned, It.IsAny<CancellationToken>()))
            .ReturnsAsync([configAbandoned]);
        configServiceMock
            .Setup(c => c.GetEnabledByTopicAsync(Constants.EmailTopics.CheckoutAbandonedFirst, It.IsAny<CancellationToken>()))
            .ReturnsAsync([configFirst]);

        var emailServiceMock = new Mock<IEmailService>();
        emailServiceMock
            .Setup(e => e.QueueDeliveryAsync(
                It.IsAny<EmailConfiguration>(),
                It.IsAny<Merchello.Core.Notifications.Base.MerchelloNotification>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OutboundDelivery { Id = Guid.NewGuid(), Status = OutboundDeliveryStatus.Pending });

        var handler = new EmailNotificationHandler(
            configServiceMock.Object,
            emailServiceMock.Object,
            Options.Create(new EmailSettings()),
            NullLogger<EmailNotificationHandler>.Instance,
            abandonedCheckoutService: abandonedService);

        var now = DateTime.UtcNow;
        var unsubCheckout = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            Email = "unsub@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            IsUnsubscribed = true,
            AcceptsMarketing = true,
            DateCreated = now.AddHours(-2)
        };
        var noConsentCheckout = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            Email = "noconsent@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            IsUnsubscribed = false,
            AcceptsMarketing = false,
            DateCreated = now.AddHours(-2)
        };
        var anonymizedCustomer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = "anon@example.com",
            AcceptsMarketing = false,
            IsAnonymized = true,
            DateCreated = now.AddDays(-1)
        };
        var anonCheckout = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            CustomerId = anonymizedCustomer.Id,
            Email = "anon@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            AcceptsMarketing = true,
            DateCreated = now.AddHours(-2)
        };
        var eligibleCheckout = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            Email = "consented@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            IsUnsubscribed = false,
            AcceptsMarketing = true,
            DateCreated = now.AddHours(-2)
        };

        await using (var db = _fixture.CreateDbContext())
        {
            db.Customers.Add(anonymizedCustomer);
            db.AbandonedCheckouts.AddRange(unsubCheckout, noConsentCheckout, anonCheckout, eligibleCheckout);
            await db.SaveChangesAsync();
        }

        // All 3 suppressed checkouts must NOT queue emails for CheckoutAbandoned OR CheckoutAbandonedFirst
        foreach (var suppressed in new[] { unsubCheckout, noConsentCheckout, anonCheckout })
        {
            await handler.HandleAsync(
                new CheckoutAbandonedNotification(suppressed.Id, null, suppressed.Email, null, 50m, "USD", null),
                CancellationToken.None);
            await handler.HandleAsync(
                new CheckoutAbandonedFirstNotification { AbandonedCheckoutId = suppressed.Id, CustomerEmail = suppressed.Email },
                CancellationToken.None);
        }

        emailServiceMock.Verify(
            e => e.QueueDeliveryAsync(
                It.IsAny<EmailConfiguration>(),
                It.IsAny<CheckoutAbandonedNotification>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        emailServiceMock.Verify(
            e => e.QueueDeliveryAsync(
                It.IsAny<EmailConfiguration>(),
                It.IsAny<CheckoutAbandonedFirstNotification>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);

        // Eligible consented checkout DOES queue emails
        await handler.HandleAsync(
            new CheckoutAbandonedNotification(eligibleCheckout.Id, null, eligibleCheckout.Email, null, 50m, "USD", null),
            CancellationToken.None);

        emailServiceMock.Verify(
            e => e.QueueDeliveryAsync(
                configAbandoned,
                It.IsAny<CheckoutAbandonedNotification>(),
                eligibleCheckout.Id,
                "AbandonedCheckout",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task S04_05_AbandonedCheckoutService_ResendAndDetect_EnforceConsentUnsubscribeAndAnonymization()
    {
        var publishedAbandoned = new List<CheckoutAbandonedNotification>();
        var publishedFirst = new List<CheckoutAbandonedFirstNotification>();
        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishAsync(It.IsAny<CheckoutAbandonedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<CheckoutAbandonedNotification, CancellationToken>((n, _) => publishedAbandoned.Add(n))
            .Returns(Task.CompletedTask);
        publisherMock
            .Setup(p => p.PublishAsync(It.IsAny<CheckoutAbandonedFirstNotification>(), It.IsAny<CancellationToken>()))
            .Callback<CheckoutAbandonedFirstNotification, CancellationToken>((n, _) => publishedFirst.Add(n))
            .Returns(Task.CompletedTask);

        var requireConsent = false;
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MerchelloStoreRuntimeSettings
            {
                AbandonedCheckout = new AbandonedCheckoutSettings
                {
                    Enabled = true,
                    RequireMarketingConsent = requireConsent,
                    MaxRecoveryEmails = 3
                }
            });

        var service = new AbandonedCheckoutService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            publisherMock.Object,
            Options.Create(new AbandonedCheckoutSettings { Enabled = true, MaxRecoveryEmails = 3 }),
            Options.Create(new MerchelloSettings()),
            NullLogger<AbandonedCheckoutService>.Instance,
            storeSettingsService: storeSettingsMock.Object);

        var now = DateTime.UtcNow;

        // Seed enabled recovery email config so Resend would otherwise proceed
        await using (var db = _fixture.CreateDbContext())
        {
            db.EmailConfigurations.Add(new EmailConfiguration
            {
                Id = Guid.NewGuid(),
                Name = "First Recovery",
                Topic = Constants.EmailTopics.CheckoutAbandonedFirst,
                TemplatePath = "AbandonedCheckout.cshtml",
                ToExpression = "{{checkout.customerEmail}}",
                SubjectExpression = "Come back",
                Enabled = true
            });
            await db.SaveChangesAsync();
        }

        // Helper to seed non-empty basket
        async Task<Guid> CreateBasketAsync()
        {
            var basket = new Basket
            {
                Id = Guid.NewGuid(),
                Currency = "USD",
                CurrencySymbol = "$",
                LineItems =
                [
                    new Merchello.Core.Accounting.Models.LineItem
                    {
                        Id = Guid.NewGuid(),
                        Name = "Test Item",
                        Quantity = 1,
                        Amount = 25m,
                        LineItemType = Merchello.Core.Accounting.Models.LineItemType.Product
                    }
                ]
            };
            await using var db = _fixture.CreateDbContext();
            db.Baskets.Add(basket);
            await db.SaveChangesAsync();
            return basket.Id;
        }

        // Case 1: Cross-checkout email opt-out (older row unsubscribed, new row not opted in)
        var olderUnsub = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            Email = "cross-unsub@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            IsUnsubscribed = true,
            DateCreated = now.AddDays(-2)
        };
        var newerCrossUnsub = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            BasketId = await CreateBasketAsync(),
            Email = "cross-unsub@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            IsUnsubscribed = false,
            AcceptsMarketing = false,
            DateCreated = now.AddHours(-3),
            DateAbandoned = now.AddHours(-2),
            RecoveryToken = "tok-cross"
        };

        // Case 2: Live customer withdrew marketing consent AFTER checkout creation
        var optedOutCustomer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = "withdrew@example.com",
            AcceptsMarketing = false,
            AcceptsMarketingUpdatedAtUtc = now.AddMinutes(-10),
            DateCreated = now.AddDays(-5)
        };
        var withdrewCheckout = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            BasketId = await CreateBasketAsync(),
            CustomerId = optedOutCustomer.Id,
            Email = "withdrew@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            AcceptsMarketing = true,
            DateCreated = now.AddHours(-3),
            DateAbandoned = now.AddHours(-2),
            RecoveryToken = "tok-withdrew"
        };

        // Case 3: Anonymized customer
        var anonCustomer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = "erased@example.com",
            AcceptsMarketing = false,
            IsAnonymized = true,
            DateCreated = now.AddDays(-5)
        };
        var anonCheckout = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            BasketId = await CreateBasketAsync(),
            CustomerId = anonCustomer.Id,
            Email = "erased@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            AcceptsMarketing = true,
            DateCreated = now.AddHours(-3),
            DateAbandoned = now.AddHours(-2),
            RecoveryToken = "tok-anon"
        };

        // Case 4: RequireMarketingConsent = true & AcceptsMarketing = false
        var noConsentCheckout = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            BasketId = await CreateBasketAsync(),
            Email = "noconsent-resend@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            AcceptsMarketing = false,
            DateCreated = now.AddHours(-3),
            DateAbandoned = now.AddHours(-2),
            RecoveryToken = "tok-noconsent"
        };

        // Case 5: DetectAbandonedCheckoutsAsync with one suppressed Active checkout + one eligible Active checkout
        var activeSuppressed = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            BasketId = await CreateBasketAsync(),
            CustomerId = optedOutCustomer.Id,
            Email = "withdrew@example.com",
            Status = AbandonedCheckoutStatus.Active,
            AcceptsMarketing = true,
            DateCreated = now.AddHours(-3),
            LastActivityUtc = now.AddHours(-2)
        };
        var activeEligible = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            BasketId = await CreateBasketAsync(),
            Email = "happy-buyer@example.com",
            Status = AbandonedCheckoutStatus.Active,
            AcceptsMarketing = true,
            DateCreated = now.AddHours(-3),
            LastActivityUtc = now.AddHours(-2)
        };

        await using (var db = _fixture.CreateDbContext())
        {
            db.Customers.AddRange(optedOutCustomer, anonCustomer);
            db.AbandonedCheckouts.AddRange(
                olderUnsub,
                newerCrossUnsub,
                withdrewCheckout,
                anonCheckout,
                noConsentCheckout,
                activeSuppressed,
                activeEligible);
            await db.SaveChangesAsync();
        }

        // Manual Resend must reject cross-checkout opt-out, withdrawn consent, and anonymized customer
        (await service.ResendRecoveryEmailAsync(newerCrossUnsub.Id)).Success.ShouldBeFalse();
        (await service.ResendRecoveryEmailAsync(withdrewCheckout.Id)).Success.ShouldBeFalse();
        (await service.ResendRecoveryEmailAsync(anonCheckout.Id)).Success.ShouldBeFalse();

        // When RequireMarketingConsent = true, manual Resend rejects non-consented checkout
        requireConsent = true;
        (await service.ResendRecoveryEmailAsync(noConsentCheckout.Id)).Success.ShouldBeFalse();
        publishedFirst.ShouldBeEmpty();

        // DetectAbandonedCheckoutsAsync marks both Abandoned in DB, but only publishes notification for eligible checkout
        await service.DetectAbandonedCheckoutsAsync(TimeSpan.FromHours(1));

        await using (var verifyDb = _fixture.CreateDbContext())
        {
            (await verifyDb.AbandonedCheckouts.AsNoTracking().SingleAsync(x => x.Id == activeSuppressed.Id))
                .Status.ShouldBe(AbandonedCheckoutStatus.Abandoned);
            (await verifyDb.AbandonedCheckouts.AsNoTracking().SingleAsync(x => x.Id == activeEligible.Id))
                .Status.ShouldBe(AbandonedCheckoutStatus.Abandoned);
        }

        publishedAbandoned.Count.ShouldBe(1);
        publishedAbandoned[0].AbandonedCheckoutId.ShouldBe(activeEligible.Id);
    }

    // =========================================================================
    // S04-09: CheckoutContentFinder reads custom RecoveryUrlBase from DB store settings
    // =========================================================================

    [Fact]
    public async Task S04_09_CheckoutContentFinder_MatchesDbConfiguredCustomRecoveryUrlBase_OnDefaultAndPrefixedStore()
    {
        var ukStoreId = Guid.NewGuid();
        var defaultStore = new MerchelloStore
        {
            Id = Guid.NewGuid(),
            StoreKey = "default",
            DisplayName = "Default Store",
            IsDefault = true,
            IsActive = true,
            Domains = []
        };
        var ukStore = new MerchelloStore
        {
            Id = ukStoreId,
            StoreKey = "uk",
            DisplayName = "UK Store",
            IsDefault = false,
            IsActive = true,
            Domains =
            [
                new MerchelloStoreDomain
                {
                    Id = Guid.NewGuid(),
                    StoreId = ukStoreId,
                    Hostname = "*",
                    PathPrefix = "/uk",
                    IsPrimary = true
                }
            ]
        };

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock
            .Setup(m => m.ResolveStoreAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? _, Guid? _, string? _, string? path, CancellationToken _) =>
                path != null && path.StartsWith("/uk/", StringComparison.OrdinalIgnoreCase)
                    ? (ukStore, true)
                    : (defaultStore, true));

        var services = new ServiceCollection();
        services.AddScoped<IStoreContext, StoreContext>();
        services.AddSingleton(multiStoreMock.Object);
        services.AddScoped<IMerchelloStoreSettingsService>(sp =>
        {
            var sc = sp.GetRequiredService<IStoreContext>();
            var settingsMock = new Mock<IMerchelloStoreSettingsService>();
            settingsMock
                .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new MerchelloStoreRuntimeSettings
                {
                    AbandonedCheckout = new AbandonedCheckoutSettings
                    {
                        RecoveryUrlBase = sc.CurrentStoreId == ukStoreId ? "/bag/restore" : "/cart/recover"
                    }
                });
            return settingsMock.Object;
        });

        await using var sp = services.BuildServiceProvider();

        // Static appsettings keeps default "/checkout/recover" while DB store settings override it
        var finder = new CheckoutContentFinder(
            NullLogger<CheckoutContentFinder>.Instance,
            abandonedCheckoutOptions: Options.Create(new AbandonedCheckoutSettings { RecoveryUrlBase = "/checkout/recover" }),
            scopeFactory: sp.GetRequiredService<IServiceScopeFactory>());

        // 1. Default store custom RecoveryUrlBase "/cart/recover/{token}"
        IPublishedContent? defaultPublished = null;
        var defaultReq = new Mock<IPublishedRequestBuilder>();
        defaultReq.Setup(r => r.AbsolutePathDecoded).Returns("cart/recover/token-123");
        defaultReq.Setup(r => r.SetPublishedContent(It.IsAny<IPublishedContent>()))
            .Callback<IPublishedContent>(c => defaultPublished = c)
            .Returns(defaultReq.Object);

        (await finder.TryFindContent(defaultReq.Object)).ShouldBeTrue();
        defaultPublished.ShouldBeOfType<MerchelloCheckoutPage>();

        // 2. Secondary prefixed store "/uk" custom RecoveryUrlBase "/bag/restore/{token}"
        IPublishedContent? ukPublished = null;
        var ukReq = new Mock<IPublishedRequestBuilder>();
        ukReq.Setup(r => r.AbsolutePathDecoded).Returns("uk/bag/restore/token-456");
        ukReq.Setup(r => r.SetPublishedContent(It.IsAny<IPublishedContent>()))
            .Callback<IPublishedContent>(c => ukPublished = c)
            .Returns(ukReq.Object);

        (await finder.TryFindContent(ukReq.Object)).ShouldBeTrue();
        var ukPage = ukPublished.ShouldBeOfType<MerchelloCheckoutPage>();
        ukPage.StorePathPrefix.ShouldBe("/uk");

        // 3. Unrelated path still returns false
        var unrelatedReq = new Mock<IPublishedRequestBuilder>();
        unrelatedReq.Setup(r => r.AbsolutePathDecoded).Returns("blog/hello-world");
        (await finder.TryFindContent(unrelatedReq.Object)).ShouldBeFalse();
    }

    private sealed class ScopedDisposableDelayedEmailSender(
        TaskCompletionSource sendStarted,
        TaskCompletionSource allowCompletion,
        TaskCompletionSource sendFinished) : IEmailSender, IDisposable
    {
        private bool _disposed;

        public bool CanSendRequiredEmail() => !_disposed;

        public bool IsEmailConfigured() => !_disposed;

        public Task<bool> IsEmailAvailableAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(!_disposed);

        public async Task SendAsync(EmailMessage message, string emailType)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(ScopedDisposableDelayedEmailSender));
            }

            sendStarted.TrySetResult();
            await allowCompletion.Task;

            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(ScopedDisposableDelayedEmailSender));
            }

            sendFinished.TrySetResult();
        }

        public Task SendAsync(EmailMessage message, string emailType, bool enableNotification) =>
            SendAsync(message, emailType);

        public Task SendAsync(EmailMessage message, string emailType, bool enableNotification, TimeSpan? expires) =>
            SendAsync(message, emailType);

        public void Dispose() => _disposed = true;
    }
}
