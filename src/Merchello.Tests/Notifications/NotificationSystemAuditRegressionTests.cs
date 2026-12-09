using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.ArchitectureAnalyzers.Analyzers;
using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Core;
using Merchello.Core.Checkout.Handlers;
using Merchello.Core.DigitalProducts.Handlers;
using Merchello.Core.DraftOrders.Handlers;
using Merchello.Core.Email.Handlers;
using Merchello.Core.Email.Services;
using Merchello.Core.Fulfilment.Handlers;
using Merchello.Core.GiftCards.Handlers;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Handlers;
using Merchello.Core.Notifications.SavedPaymentMethodNotifications;
using Merchello.Core.Payments.Handlers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols.Notifications;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Search.Handlers;
using Merchello.Core.Subscriptions.Handlers;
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
    public void Startup_RegistersEveryCoreNotificationHandlerInterface_WithoutMissingOrDuplicateEntries()
    {
        var handlerTypes = new[]
        {
            typeof(InvoiceTimelineHandler),
            typeof(FulfilmentTimelineHandler),
            typeof(EmailNotificationHandler),
            typeof(WebhookNotificationHandler),
            typeof(AbandonedCheckoutConversionHandler),
            typeof(DraftOrderCheckoutCompletionHandler),
            typeof(DigitalProductPaymentHandler),
            typeof(GiftCardPurchaseFulfilmentHandler),
            typeof(SubscriptionCheckoutHandler),
            typeof(PaymentDisputeOrderHoldHandler),
            typeof(PaymentPostPurchaseHandler),
            typeof(FulfilmentOrderSubmissionHandler),
            typeof(FulfilmentHoldReleaseHandler),
            typeof(FulfilmentCancellationHandler),
            typeof(FulfilmentAutoShipmentHandler),
            typeof(PaymentLinkLifecycleHandler),
            typeof(UpsellEmailEnrichmentHandler),
            typeof(UpsellConversionHandler),
            typeof(AutoAddRemovalTracker),
            typeof(AutoAddUpsellHandler),
            typeof(SearchIndexNotificationHandler),
            typeof(UcpOrderWebhookHandler)
        };

        var startupText = StartupSourceReader.ReadAllRegistrationSources();
        var regPattern = new Regex(
            @"AddNotificationAsyncHandler<\s*(?<notif>[^,>]+)\s*,\s*(?<handler>[^>\s]+)\s*>",
            RegexOptions.Compiled);

        var registrations = regPattern.Matches(startupText)
            .Select(m => (
                Notification: ExtractSimpleName(m.Groups["notif"].Value),
                Handler: ExtractSimpleName(m.Groups["handler"].Value)))
            .ToList();

        // No duplicate (Notification, Handler) registrations in startup
        var duplicates = registrations
            .GroupBy(r => r)
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key.Handler} -> {g.Key.Notification} ({g.Count()}x)")
            .ToList();
        duplicates.ShouldBeEmpty($"Duplicate startup notification registrations: {string.Join(", ", duplicates)}");

        foreach (var handlerType in handlerTypes)
        {
            var expected = handlerType.GetInterfaces()
                .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(INotificationAsyncHandler<>))
                .Select(i => i.GetGenericArguments()[0].Name)
                .Distinct(StringComparer.Ordinal)
                .ToHashSet(StringComparer.Ordinal);

            var actual = registrations
                .Where(r => string.Equals(r.Handler, handlerType.Name, StringComparison.Ordinal))
                .Select(r => r.Notification)
                .ToHashSet(StringComparer.Ordinal);

            var missing = expected.Except(actual, StringComparer.Ordinal).OrderBy(x => x).ToList();
            missing.ShouldBeEmpty($"Missing startup registrations for {handlerType.Name}: {string.Join(", ", missing)}");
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
