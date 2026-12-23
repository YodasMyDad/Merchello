using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.ArchitectureAnalyzers.Analyzers;
using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Core;
using Merchello.Core.Accounting.Handlers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Email;
using Merchello.Core.Email.Handlers;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Notifications.BasketNotifications;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.SavedPaymentMethodNotifications;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Protocols.Notifications;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Tax.Handlers;
using Merchello.Core.Caching.Handlers;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Webhooks.Handlers;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Cms.Core.Events;
using Xunit;

namespace Merchello.Tests.Notifications;

public class NotificationSystemAuditRegressionTests
{
    private static readonly MetadataReference[] AnalyzerReferences =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location)
    ];

    [Fact]
    public void StartupRegistrations_CommentedOutRegistration_DoesNotCount()
    {
        const string source = """
            builder.AddNotificationAsyncHandler<OrderCreatedNotification, FirstHandler>();
            // builder.AddNotificationAsyncHandler<OrderCreatedNotification, SecondHandler>();
            """;

        StartupNotificationRegistrations.Parse(source)
            .ShouldBe([(true, "OrderCreatedNotification", "FirstHandler")]);
    }

    [Fact]
    public void TestFixture_HandlerMissingFromStartup_IsRejected()
    {
        StartupNotificationRegistrations.EnsureRegistered(typeof(PostPurchaseChargeFailedHandler), typeof(PaymentFailedNotification));

        Should.Throw<InvalidOperationException>(() => StartupNotificationRegistrations.EnsureRegistered(
            typeof(PostPurchaseChargeFailedHandler), typeof(PaymentCreatedNotification)));
    }

    [Fact]
    public void Startup_RegistersEveryCoreNotificationHandlerInterface_WithoutMissingOrDuplicateEntries()
    {
        var handlerTypes = typeof(WebhookNotificationHandler).Assembly
            .GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && !t.IsGenericTypeDefinition)
            .Where(t => t.GetInterfaces().Any(i =>
                i.IsGenericType &&
                (i.GetGenericTypeDefinition() == typeof(INotificationAsyncHandler<>) ||
                 i.GetGenericTypeDefinition() == typeof(INotificationHandler<>))))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

        handlerTypes.ShouldNotBeEmpty();
        handlerTypes.ShouldContain(typeof(TaxTransactionLifecycleHandler));
        handlerTypes.ShouldContain(typeof(MerchelloProviderCacheInvalidationHandler));

        var registrations = StartupNotificationRegistrations.All;

        // No duplicate (IsAsync, Notification, Handler) registrations in startup
        var duplicates = registrations
            .GroupBy(r => r)
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key.Handler} -> {g.Key.Notification} ({(g.Key.IsAsync ? "async" : "sync")}, {g.Count()}x)")
            .ToList();
        duplicates.ShouldBeEmpty($"Duplicate startup notification registrations: {string.Join(", ", duplicates)}");

        foreach (var handlerType in handlerTypes)
        {
            var expectedAsync = handlerType.GetInterfaces()
                .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(INotificationAsyncHandler<>))
                .Select(i => i.GetGenericArguments()[0].Name)
                .Distinct(StringComparer.Ordinal)
                .ToHashSet(StringComparer.Ordinal);

            var actualAsync = registrations
                .Where(r => r.IsAsync && string.Equals(r.Handler, handlerType.Name, StringComparison.Ordinal))
                .Select(r => r.Notification)
                .ToHashSet(StringComparer.Ordinal);

            var missingAsync = expectedAsync.Except(actualAsync, StringComparer.Ordinal).OrderBy(x => x).ToList();
            missingAsync.ShouldBeEmpty($"Missing async startup registrations for {handlerType.Name}: {string.Join(", ", missingAsync)}");

            var expectedSync = handlerType.GetInterfaces()
                .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(INotificationHandler<>))
                .Select(i => i.GetGenericArguments()[0].Name)
                .Distinct(StringComparer.Ordinal)
                .ToHashSet(StringComparer.Ordinal);

            var actualSync = registrations
                .Where(r => !r.IsAsync && string.Equals(r.Handler, handlerType.Name, StringComparison.Ordinal))
                .Select(r => r.Notification)
                .ToHashSet(StringComparer.Ordinal);

            var missingSync = expectedSync.Except(actualSync, StringComparer.Ordinal).OrderBy(x => x).ToList();
            missingSync.ShouldBeEmpty($"Missing sync startup registrations for {handlerType.Name}: {string.Join(", ", missingSync)}");
        }
    }

    [Fact]
    public void AutomateStartup_RegistersEveryBridgeNotificationHandlerInterface_WithoutMissingOrDuplicateEntries()
    {
        var repoRoot = ResolveRepoRoot();
        var automateStartupPath = Path.Combine(
            repoRoot,
            "src",
            "Merchello.Automate",
            "DependencyInjection",
            "MerchelloAutomateBuilderExtensions.cs");
        var source = File.ReadAllText(automateStartupPath);

        var regPattern = new Regex(
            @"AddNotificationAsyncHandler<\s*(?<notif>[^,>]+)\s*,\s*MerchelloAutomateNotificationBridgeHandler\s*>",
            RegexOptions.Compiled);

        var registrations = regPattern.Matches(source)
            .Select(m => ExtractSimpleName(m.Groups["notif"].Value))
            .ToList();

        var duplicates = registrations
            .GroupBy(x => x, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key} ({g.Count()}x)")
            .ToList();
        duplicates.ShouldBeEmpty($"Duplicate Automate bridge registrations: {string.Join(", ", duplicates)}");

        var expected = typeof(MerchelloAutomateNotificationBridgeHandler)
            .GetInterfaces()
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(INotificationAsyncHandler<>))
            .Select(i => i.GetGenericArguments()[0].Name)
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);

        var missing = expected.Except(registrations, StringComparer.Ordinal).OrderBy(x => x).ToList();
        missing.ShouldBeEmpty($"Missing Automate bridge registrations: {string.Join(", ", missing)}");
    }

    [Fact]
    public void WebhookTopicRegistry_AllSamplePayloadsAreValidJson_AndSubscriptionSamplesMatchEmittedSchema()
    {
        var registry = new WebhookTopicRegistry();
        var topics = registry.GetAllTopics().ToList();
        topics.ShouldNotBeEmpty();

        foreach (var topic in topics)
        {
            topic.SamplePayload.ShouldNotBeNullOrWhiteSpace($"Topic '{topic.Key}' must have a sample payload.");
            using var doc = JsonDocument.Parse(topic.SamplePayload!);
            doc.RootElement.ValueKind.ShouldBe(JsonValueKind.Object);

            if (topic.Key.StartsWith("subscription.", StringComparison.Ordinal))
            {
                doc.RootElement.TryGetProperty("subscriptionNumber", out _).ShouldBeFalse(
                    $"Subscription webhook topic '{topic.Key}' sample payload must not reference fictional 'subscriptionNumber'.");
                doc.RootElement.TryGetProperty("planName", out _).ShouldBeTrue(
                    $"Subscription webhook topic '{topic.Key}' sample payload should include 'planName'.");
                doc.RootElement.TryGetProperty("providerSubscriptionId", out _).ShouldBeTrue(
                    $"Subscription webhook topic '{topic.Key}' sample payload should include 'providerSubscriptionId'.");
            }
        }
    }

    [Fact]
    public void EmailTopicRegistry_AllTopicsMapToNotificationHandledByEmailNotificationHandler()
    {
        var registry = new EmailTopicRegistry();
        var handledTypes = typeof(EmailNotificationHandler)
            .GetInterfaces()
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(INotificationAsyncHandler<>))
            .Select(i => i.GetGenericArguments()[0])
            .ToHashSet();

        foreach (var topic in registry.GetAllTopics())
        {
            handledTypes.ShouldContain(
                topic.NotificationType,
                $"Email topic '{topic.Topic}' maps to {topic.NotificationType.Name}, which must be handled by EmailNotificationHandler.");
        }
    }

    [Fact]
    public async Task WebhookNotificationHandler_SetsWebhooksQueuedAndLastDeliveryIdState_WhenDeliveryQueued()
    {
        var deliveryId = Guid.NewGuid();
        var webhookService = new Mock<IWebhookService>();
        webhookService
            .Setup(s => s.QueueDeliveryAsync(
                Constants.WebhookTopics.CheckoutAbandonedFirst,
                It.IsAny<object>(),
                It.IsAny<Guid?>(),
                "AbandonedCheckout",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(deliveryId);

        var handler = new WebhookNotificationHandler(
            webhookService.Object,
            Options.Create(new WebhookSettings()),
            NullLogger<WebhookNotificationHandler>.Instance);

        var notification = new CheckoutAbandonedFirstNotification
        {
            AbandonedCheckoutId = Guid.NewGuid(),
            CustomerEmail = "buyer@example.com",
            BasketTotal = 55m,
            CurrencyCode = "USD",
            ItemCount = 2
        };

        await handler.HandleAsync(notification, CancellationToken.None);

        notification.State.ShouldContainKey("WebhooksQueued");
        notification.State["WebhooksQueued"].ShouldBe(1);
        notification.State["LastWebhookDeliveryId"].ShouldBe(deliveryId);
    }

    [Fact]
    public async Task WebhookNotificationHandler_DoesNotSetWebhooksQueuedState_WhenNoSubscriptionsExist()
    {
        var webhookService = new Mock<IWebhookService>();
        webhookService
            .Setup(s => s.QueueDeliveryAsync(
                It.IsAny<string>(),
                It.IsAny<object>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.Empty);

        var handler = new WebhookNotificationHandler(
            webhookService.Object,
            Options.Create(new WebhookSettings()),
            NullLogger<WebhookNotificationHandler>.Instance);

        var notification = new CheckoutAbandonedFirstNotification
        {
            AbandonedCheckoutId = Guid.NewGuid(),
            CustomerEmail = "buyer@example.com",
            BasketTotal = 55m,
            CurrencyCode = "USD"
        };

        await handler.HandleAsync(notification, CancellationToken.None);

        notification.State.ContainsKey("WebhooksQueued").ShouldBeFalse();
        notification.State.ContainsKey("LastWebhookDeliveryId").ShouldBeFalse();
    }

    [Fact]
    public async Task WebhookNotificationHandler_AllStoresScope_SwitchesToEntityStoreScope_ForInvoicePaymentShipmentAndBasketCurrency()
    {
        var defaultStore = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "default", IsDefault = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", IsDefault = false };

        var storeContext = new StoreContext();
        storeContext.SetStore(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true, isAllStoresScope: true);

        var multiStoreService = new Mock<IMerchelloMultiStoreService>();
        multiStoreService.Setup(m => m.GetStoreByIdAsync(storeB.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeB);
        multiStoreService.Setup(m => m.GetDefaultStoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(defaultStore);

        var storeBInvoiceId = Guid.NewGuid();
        var storeBOrderId = Guid.NewGuid();
        var invoiceService = new Mock<IInvoiceService>();
        invoiceService
            .Setup(s => s.GetInvoiceAsync(storeBInvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice { Id = storeBInvoiceId, StoreId = storeB.Id });
        invoiceService
            .Setup(s => s.GetOrderWithDetailsAsync(storeBOrderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Order { Id = storeBOrderId, InvoiceId = storeBInvoiceId, StoreId = storeB.Id });

        var observedScopes = new List<(string Topic, Guid StoreId, string StoreKey, bool IsAllStores, bool IsDefault)>();
        var capturedBasketPayloads = new List<string>();
        var webhookService = new Mock<IWebhookService>();
        webhookService
            .Setup(s => s.QueueDeliveryAsync(
                It.IsAny<string>(),
                It.IsAny<object>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, object, Guid?, string?, CancellationToken>((topic, payload, _, _, _) =>
            {
                observedScopes.Add((topic, storeContext.CurrentStoreId, storeContext.CurrentStoreKey, storeContext.IsAllStoresScope, storeContext.IsDefaultStore));
                if (topic == Constants.WebhookTopics.BasketCreated)
                {
                    capturedBasketPayloads.Add(JsonSerializer.Serialize(payload));
                }
            })
            .ReturnsAsync(Guid.NewGuid());

        var storeSettingsService = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsService
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings
                {
                    StoreCurrencyCode = storeContext.CurrentStoreId == storeB.Id ? "EUR" : "USD"
                }
            });

        var handler = new WebhookNotificationHandler(
            webhookService.Object,
            Options.Create(new WebhookSettings()),
            NullLogger<WebhookNotificationHandler>.Instance,
            storeSettingsService: storeSettingsService.Object,
            storeContext: storeContext,
            multiStoreService: multiStoreService.Object,
            invoiceService: invoiceService.Object);

        // 1. Store B invoice while ambient context is All Stores
        await handler.HandleAsync(new InvoiceSavedNotification(new Invoice { Id = storeBInvoiceId, StoreId = storeB.Id }), CancellationToken.None);
        storeContext.IsAllStoresScope.ShouldBeTrue();

        // 2. Legacy default-store invoice (StoreId == null) while ambient context is All Stores
        await handler.HandleAsync(new InvoiceSavedNotification(new Invoice { Id = Guid.NewGuid(), StoreId = null }), CancellationToken.None);
        storeContext.IsAllStoresScope.ShouldBeTrue();

        // 3. Payment without hydrated Invoice navigation resolves StoreId via IInvoiceService
        await handler.HandleAsync(
            new PaymentCreatedNotification(new Payment
            {
                Id = Guid.NewGuid(),
                InvoiceId = storeBInvoiceId,
                PaymentSuccess = true,
                PaymentType = PaymentType.Payment
            }),
            CancellationToken.None);
        storeContext.IsAllStoresScope.ShouldBeTrue();

        // 4. Shipment without hydrated Order navigation resolves StoreId via IInvoiceService
        await handler.HandleAsync(
            new ShipmentCreatedNotification(new Shipment
            {
                Id = Guid.NewGuid(),
                OrderId = storeBOrderId
            }),
            CancellationToken.None);
        storeContext.IsAllStoresScope.ShouldBeTrue();

        // 5. BasketCreated resolves runtime store currency INSIDE Store B scope
        await handler.HandleAsync(
            new BasketCreatedNotification(new Basket { Id = Guid.NewGuid(), StoreId = storeB.Id, Currency = "EUR" }),
            CancellationToken.None);
        storeContext.IsAllStoresScope.ShouldBeTrue();

        observedScopes.Count.ShouldBe(6);
        observedScopes[0].ShouldBe((Constants.WebhookTopics.InvoiceCreated, storeB.Id, "store-b", false, false));
        observedScopes[1].ShouldBe((Constants.WebhookTopics.InvoiceCreated, defaultStore.Id, "default", false, true));
        observedScopes[2].ShouldBe((Constants.WebhookTopics.PaymentCaptured, storeB.Id, "store-b", false, false));
        observedScopes[3].ShouldBe((Constants.WebhookTopics.InvoicePaid, storeB.Id, "store-b", false, false));
        observedScopes[4].ShouldBe((Constants.WebhookTopics.ShipmentCreated, storeB.Id, "store-b", false, false));
        observedScopes[5].ShouldBe((Constants.WebhookTopics.BasketCreated, storeB.Id, "store-b", false, false));

        capturedBasketPayloads.ShouldHaveSingleItem();
        using var basketDoc = JsonDocument.Parse(capturedBasketPayloads[0]);
        basketDoc.RootElement.GetProperty("StoreCurrencyCode").GetString().ShouldBe("EUR");
    }

    [Fact]
    public async Task WebhookNotificationHandler_GiftCardWithNullCode_MasksSafelyWithoutThrowing()
    {
        string? capturedPayload = null;
        var webhookService = new Mock<IWebhookService>();
        webhookService
            .Setup(s => s.QueueDeliveryAsync(
                Constants.WebhookTopics.GiftCardCreated,
                It.IsAny<object>(),
                It.IsAny<Guid?>(),
                "GiftCard",
                It.IsAny<CancellationToken>()))
            .Callback<string, object, Guid?, string?, CancellationToken>((_, payload, _, _, _) =>
                capturedPayload = JsonSerializer.Serialize(payload))
            .ReturnsAsync(Guid.NewGuid());

        var handler = new WebhookNotificationHandler(
            webhookService.Object,
            Options.Create(new WebhookSettings()),
            NullLogger<WebhookNotificationHandler>.Instance);

        var giftCard = new GiftCard { Id = Guid.NewGuid(), Code = null! };
        await handler.HandleAsync(new GiftCardCreatedNotification(giftCard), CancellationToken.None);

        capturedPayload.ShouldNotBeNull();
        using var doc = JsonDocument.Parse(capturedPayload!);
        doc.RootElement.GetProperty("MaskedCode").GetString().ShouldBe("****");
    }

    [Fact]
    public async Task EmailNotificationHandler_AllStoresScope_SwitchesToEntityStoreScope_AndRestoresAmbientScope()
    {
        var defaultStore = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "default", IsDefault = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", IsDefault = false };

        var storeContext = new StoreContext();
        storeContext.SetStore(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true, isAllStoresScope: true);

        var multiStoreService = new Mock<IMerchelloMultiStoreService>();
        multiStoreService.Setup(m => m.GetStoreByIdAsync(storeB.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeB);
        multiStoreService.Setup(m => m.GetDefaultStoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(defaultStore);

        var storeBInvoiceId = Guid.NewGuid();
        var invoiceService = new Mock<IInvoiceService>();
        invoiceService
            .Setup(s => s.GetInvoiceAsync(storeBInvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice { Id = storeBInvoiceId, StoreId = storeB.Id });

        var storeBConfig = new EmailConfiguration { Id = Guid.NewGuid(), StoreId = storeB.Id, Topic = Constants.EmailTopics.OrderCreated, Enabled = true };
        var defaultConfig = new EmailConfiguration { Id = Guid.NewGuid(), StoreId = null, Topic = Constants.EmailTopics.OrderCreated, Enabled = true };

        var observedConfigQueryScopes = new List<(string Topic, Guid StoreId, bool IsAllStores, bool IsDefault)>();
        var configService = new Mock<IEmailConfigurationService>();
        configService
            .Setup(s => s.GetEnabledByTopicAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string topic, CancellationToken _) =>
            {
                observedConfigQueryScopes.Add((topic, storeContext.CurrentStoreId, storeContext.IsAllStoresScope, storeContext.IsDefaultStore));
                return storeContext.CurrentStoreId == storeB.Id ? [storeBConfig] : [defaultConfig];
            });

        var queuedConfigIds = new List<Guid>();
        var emailService = new Mock<IEmailService>();
        emailService
            .Setup(s => s.QueueDeliveryAsync(
                It.IsAny<EmailConfiguration>(),
                It.IsAny<OrderCreatedNotification>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<EmailConfiguration, OrderCreatedNotification, Guid?, string?, CancellationToken>((cfg, _, _, _, _) =>
            {
                storeContext.IsAllStoresScope.ShouldBeFalse();
                queuedConfigIds.Add(cfg.Id);
            })
            .ReturnsAsync(new OutboundDelivery { Id = Guid.NewGuid(), Status = OutboundDeliveryStatus.Succeeded });

        var handler = new EmailNotificationHandler(
            configService.Object,
            emailService.Object,
            Options.Create(new EmailSettings()),
            NullLogger<EmailNotificationHandler>.Instance,
            storeContext: storeContext,
            multiStoreService: multiStoreService.Object,
            invoiceService: invoiceService.Object);

        // Store B order under All Stores scope -> ONLY Store B email config is queried & queued
        await handler.HandleAsync(new OrderCreatedNotification(new Order { Id = Guid.NewGuid(), InvoiceId = storeBInvoiceId, StoreId = storeB.Id }), CancellationToken.None);
        storeContext.IsAllStoresScope.ShouldBeTrue();

        // Default-store order (StoreId == null) under All Stores scope -> ONLY default-store email config is queried & queued
        await handler.HandleAsync(new OrderCreatedNotification(new Order { Id = Guid.NewGuid(), StoreId = null }), CancellationToken.None);
        storeContext.IsAllStoresScope.ShouldBeTrue();

        observedConfigQueryScopes.ShouldBe(
        [
            (Constants.EmailTopics.OrderCreated, storeB.Id, false, false),
            (Constants.EmailTopics.OrderCreated, defaultStore.Id, false, true)
        ]);
        queuedConfigIds.ShouldBe([storeBConfig.Id, defaultConfig.Id]);
    }

    [Fact]
    public async Task EmailNotificationHandler_PaymentCapturedNotification_PropagatesEmailsQueuedAndLastDeliveryIdState()
    {
        var deliveryId = Guid.NewGuid();
        var config = new EmailConfiguration { Id = Guid.NewGuid(), Topic = Constants.EmailTopics.InvoicePaid, Enabled = true };

        var configService = new Mock<IEmailConfigurationService>();
        configService
            .Setup(s => s.GetEnabledByTopicAsync(Constants.EmailTopics.InvoicePaid, It.IsAny<CancellationToken>()))
            .ReturnsAsync([config]);

        var emailService = new Mock<IEmailService>();
        emailService
            .Setup(s => s.QueueDeliveryAsync(
                config,
                It.IsAny<PaymentCreatedNotification>(),
                It.IsAny<Guid?>(),
                "Invoice",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OutboundDelivery { Id = deliveryId, Status = OutboundDeliveryStatus.Succeeded });

        var paymentService = new Mock<IPaymentService>();
        paymentService
            .Setup(s => s.GetInvoicePaymentStatusAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.Paid);

        var handler = new EmailNotificationHandler(
            configService.Object,
            emailService.Object,
            Options.Create(new EmailSettings()),
            NullLogger<EmailNotificationHandler>.Instance,
            paymentService: paymentService.Object);

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = Guid.NewGuid(),
            PaymentSuccess = true,
            PaymentType = PaymentType.Payment
        };
        var notification = new PaymentCapturedNotification(payment, 50m);

        await handler.HandleAsync(notification, CancellationToken.None);

        notification.State.ShouldContainKey("EmailsQueued");
        notification.State["EmailsQueued"].ShouldBe(1);
        notification.State["LastEmailDeliveryId"].ShouldBe(deliveryId);
    }

    [Fact]
    public async Task AutomateBridge_CheckoutAbandonedNotification_ForwardsActualItemCount()
    {
        MerchelloAutomateCheckoutAbandonedNotification? captured = null;

        var eventAggregator = new Mock<IEventAggregator>();
        eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<MerchelloAutomateCheckoutAbandonedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<MerchelloAutomateCheckoutAbandonedNotification, CancellationToken>((n, _) => captured = n)
            .Returns(Task.CompletedTask);

        var subscriptionRegistry = new Mock<ITriggerSubscriptionRegistry>();
        subscriptionRegistry
            .Setup(r => r.HasSubscribersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var optionsMonitor = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        optionsMonitor.Setup(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var services = new ServiceCollection();
        await using var sp = services.BuildServiceProvider();

        var bridge = new MerchelloAutomateNotificationBridgeHandler(
            eventAggregator.Object,
            sp.GetRequiredService<IServiceScopeFactory>(),
            optionsMonitor.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance,
            subscriptionRegistry.Object);

        var notification = new CheckoutAbandonedNotification(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "shopper@example.com",
            "Jane Shopper",
            125.00m,
            "USD",
            "https://store.example.com/checkout/recover/tok",
            formattedTotal: "$125.00",
            itemCount: 4);

        await bridge.HandleAsync(notification, CancellationToken.None);

        captured.ShouldNotBeNull();
        captured!.ItemCount.ShouldBe(4);
        captured.Stage.ShouldBe("Detected");
    }

    [Fact]
    public void CancelableNotifications_ExposeTypedEntityAliases()
    {
        var method = new SavedPaymentMethod { Id = Guid.NewGuid() };
        new SavedPaymentMethodCreatingNotification(method).SavedPaymentMethod.ShouldBeSameAs(method);
        new SavedPaymentMethodDeletingNotification(method).SavedPaymentMethod.ShouldBeSameAs(method);

        var httpContext = new DefaultHttpContext();
        new AgentAuthenticatingNotification(httpContext.Request, "ucp", "agent-1").Request.ShouldBeSameAs(httpContext.Request);

        var payloadObj = new object();
        new ProtocolCartCreatingNotification(payloadObj, "ucp", null).Request.ShouldBeSameAs(payloadObj);
        new ProtocolCartUpdatingNotification("cart-1", payloadObj, "ucp", null).Request.ShouldBeSameAs(payloadObj);
        new ProtocolSessionCreatingNotification(payloadObj, "ucp", null).Request.ShouldBeSameAs(payloadObj);
        new ProtocolSessionUpdatingNotification("sess-1", payloadObj, "ucp", null).Request.ShouldBeSameAs(payloadObj);
        new ProtocolSessionCompletingNotification("sess-1", payloadObj, "ucp", null).PaymentData.ShouldBeSameAs(payloadObj);

        new ProtocolWebhookSendingNotification("{\"ok\":true}", "https://example.com/hook", "order.shipped", "ucp")
            .Payload.ShouldBe("{\"ok\":true}");
    }

    [Fact]
    public async Task Merch017_FlagsUnsafeSyncNotificationHandler_AndAllowsTryCatchCancelableAndCacheRefresher()
    {
        const string code = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Umbraco.Cms.Core.Notifications
            {
                public interface INotification { }
                public interface ICancelableNotification : INotification { bool Cancel { get; set; } }
            }

            namespace Umbraco.Cms.Core.Events
            {
                using Umbraco.Cms.Core.Notifications;
                public interface INotificationHandler<in T> where T : INotification { void Handle(T notification); }
                public interface INotificationAsyncHandler<in T> where T : INotification { Task HandleAsync(T notification, CancellationToken ct); }
            }

            namespace Merchello.Core.Sample
            {
                using Umbraco.Cms.Core.Events;
                using Umbraco.Cms.Core.Notifications;

                public class OrderCreatedNotification : INotification { }
                public class OrderCreatingNotification : ICancelableNotification { public bool Cancel { get; set; } }
                public class MerchelloCacheRefresherNotification : INotification { }

                public static class Sink { public static void Write(object value) { } }

                public class UnsafeSyncHandler : INotificationHandler<OrderCreatedNotification>
                {
                    public void Handle(OrderCreatedNotification notification)
                    {
                        Sink.Write(notification);
                    }
                }

                public class SafeSyncHandler : INotificationHandler<OrderCreatedNotification>
                {
                    public void Handle(OrderCreatedNotification notification)
                    {
                        try { Sink.Write(notification); }
                        catch (Exception) { }
                    }
                }

                public class CancelableSyncHandler : INotificationHandler<OrderCreatingNotification>
                {
                    public void Handle(OrderCreatingNotification notification)
                    {
                        Sink.Write(notification);
                    }
                }

                public class CacheRefresherSyncHandler : INotificationHandler<MerchelloCacheRefresherNotification>
                {
                    public void Handle(MerchelloCacheRefresherNotification notification)
                    {
                        Sink.Write(notification);
                    }
                }
            }
            """;

        var diagnostics = await RunAnalyzerAsync(new NotificationHandlerFaultToleranceAnalyzer(), code, "SampleSyncHandlers.cs");
        var merch017 = diagnostics.Where(d => d.Id == "MERCH017").ToList();

        merch017.Count.ShouldBe(1);
        merch017[0].GetMessage().ShouldContain("UnsafeSyncHandler");
    }

    [Fact]
    public async Task Merch020_FlagsOutOfRangePriority_ForBothAsyncAndSyncHandlers()
    {
        const string code = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Umbraco.Cms.Core.Notifications { public interface INotification { } }
            namespace Umbraco.Cms.Core.Events
            {
                using Umbraco.Cms.Core.Notifications;
                public interface INotificationHandler<in T> where T : INotification { void Handle(T notification); }
                public interface INotificationAsyncHandler<in T> where T : INotification { Task HandleAsync(T notification, CancellationToken ct); }
            }

            namespace Merchello.Core.Notifications
            {
                [AttributeUsage(AttributeTargets.Class)]
                public class NotificationHandlerPriorityAttribute(int priority = 1000) : Attribute { public int Priority { get; } = priority; }
            }

            namespace Merchello.Core.Sample
            {
                using Merchello.Core.Notifications;
                using Umbraco.Cms.Core.Events;
                using Umbraco.Cms.Core.Notifications;

                public class OrderCreatedNotification : INotification { }

                [NotificationHandlerPriority(1000)]
                public class BadEmailSyncHandler : INotificationHandler<OrderCreatedNotification>
                {
                    public void Handle(OrderCreatedNotification notification) { }
                }

                [NotificationHandlerPriority(2100)]
                public class GoodEmailSyncHandler : INotificationHandler<OrderCreatedNotification>
                {
                    public void Handle(OrderCreatedNotification notification) { }
                }
            }
            """;

        var diagnostics = await RunAnalyzerAsync(new NotificationHandlerPriorityRangeAnalyzer(), code, "SamplePriorityHandlers.cs");
        var merch020 = diagnostics.Where(d => d.Id == "MERCH020").ToList();

        merch020.Count.ShouldBe(1);
        merch020[0].GetMessage().ShouldContain("BadEmailSyncHandler");
    }

    private static string ExtractSimpleName(string typeExpression)
    {
        var cleaned = typeExpression.Trim();
        var segments = cleaned.Split('.');
        return segments[^1];
    }

    private static string ResolveRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "src", "Merchello.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Unable to locate repository root from test base directory.");
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(
        DiagnosticAnalyzer analyzer,
        string sourceCode,
        string filePath)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(sourceCode, path: filePath);
        var compilation = CSharpCompilation.Create(
            assemblyName: "Merchello.AnalyzerSubject",
            syntaxTrees: [syntaxTree],
            references: AnalyzerReferences,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var compilerErrors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        compilerErrors.ShouldBeEmpty(string.Join(Environment.NewLine, compilerErrors.Select(e => e.ToString())));

        var withAnalyzers = compilation.WithAnalyzers([analyzer]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
