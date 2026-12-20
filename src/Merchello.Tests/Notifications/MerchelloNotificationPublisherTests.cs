using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Base;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Cms.Core.Events;
using Xunit;

namespace Merchello.Tests.Notifications;

public class MerchelloNotificationPublisherTests
{
    [Fact]
    public async Task PublishAsync_ExecutesAsyncAndSyncHandlersInUnifiedPriorityOrder_WithRegistrationOrderTieBreaker()
    {
        var log = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(log);

        // Deliberately register out of priority order, mixing async and sync handlers
        services.AddTransient<INotificationAsyncHandler<SampleNotification>, LateAsyncHandler>();       // 2000
        services.AddTransient<INotificationHandler<SampleNotification>, DefaultSyncHandler>();         // 1000
        services.AddTransient<INotificationAsyncHandler<SampleNotification>, ValidationAsyncHandler>(); // 100
        services.AddTransient<INotificationHandler<SampleNotification>, EarlySyncHandler>();           // 500
        services.AddTransient<INotificationAsyncHandler<SampleNotification>, DefaultAsyncHandler>();   // 1000 (async resolves before sync on equal priority)

        await using var provider = services.BuildServiceProvider();
        var publisher = CreatePublisher(provider);
        var notification = new SampleNotification("order-1");

        await publisher.PublishAsync(notification);

        log.ShouldBe([
            "ValidationAsync:100",
            "EarlySync:500",
            "DefaultAsync:1000",
            "DefaultSync:1000",
            "LateAsync:2000"
        ]);
    }

    [Fact]
    public async Task PublishAsync_SharesStateAcrossPriorityTiers_AndBackToCaller()
    {
        var services = new ServiceCollection();
        services.AddTransient<INotificationAsyncHandler<SampleNotification>, StateProducerHandler>();
        services.AddTransient<INotificationHandler<SampleNotification>, StateConsumerSyncHandler>();

        await using var provider = services.BuildServiceProvider();
        var publisher = CreatePublisher(provider);
        var notification = new SampleNotification("order-2");

        await publisher.PublishAsync(notification);

        notification.State["producer"].ShouldBe("enriched");
        notification.State["consumerSaw"].ShouldBe("enriched");
    }

    [Fact]
    public async Task PublishAsync_IsolatesHandlerExceptions_AndRunsRemainingHandlers()
    {
        var log = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(log);
        services.AddTransient<INotificationAsyncHandler<SampleNotification>, ThrowingAsyncHandler>();
        services.AddTransient<INotificationHandler<SampleNotification>, ThrowingSyncHandler>();
        services.AddTransient<INotificationAsyncHandler<SampleNotification>, LateAsyncHandler>();

        await using var provider = services.BuildServiceProvider();
        var publisher = CreatePublisher(provider);

        await publisher.PublishAsync(new SampleNotification("order-3"));

        log.ShouldBe(["LateAsync:2000"]);
    }

    [Fact]
    public async Task PublishAsync_PostCommitCompletesAllHandlersEvenWhenCallerTokenCancelled()
    {
        var log = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(log);
        services.AddTransient<INotificationAsyncHandler<SampleNotification>, CancellationObservingAsyncHandler>();

        await using var provider = services.BuildServiceProvider();
        var publisher = CreatePublisher(provider);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await publisher.PublishAsync(new SampleNotification("order-4"), cts.Token);

        log.ShouldBe(["ObservedTokenCancelled:False"]);
    }

    [Fact]
    public async Task PublishAsync_DisposesAsyncDisposableScopedDependenciesCleanly()
    {
        var tracker = new AsyncDisposableTracker();
        var services = new ServiceCollection();
        services.AddSingleton(tracker);
        services.AddScoped<AsyncOnlyScopedDependency>();
        services.AddTransient<INotificationAsyncHandler<SampleNotification>, AsyncDependencyConsumingHandler>();

        await using var provider = services.BuildServiceProvider();
        var publisher = CreatePublisher(provider);

        await publisher.PublishAsync(new SampleNotification("order-5"));

        tracker.DisposedAsyncCount.ShouldBe(1);
    }

    [Fact]
    public async Task PublishAsync_ThrowsArgumentNullException_WhenNotificationIsNull()
    {
        var services = new ServiceCollection();
        await using var provider = services.BuildServiceProvider();
        var publisher = CreatePublisher(provider);

        await Should.ThrowAsync<ArgumentNullException>(() => publisher.PublishAsync<SampleNotification>(null!));
    }

    [Fact]
    public async Task PublishCancelableAsync_ShortCircuitsOnFirstCancel_ForAsyncAndSyncHandlers()
    {
        var log = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(log);
        services.AddTransient<INotificationHandler<SampleCancelableNotification>, CancellingSyncHandler>(); // 200
        services.AddTransient<INotificationAsyncHandler<SampleCancelableNotification>, LateCancelableAsyncHandler>(); // 1500

        await using var provider = services.BuildServiceProvider();
        var publisher = CreatePublisher(provider);
        var notification = new SampleCancelableNotification("payload");

        var cancelled = await publisher.PublishCancelableAsync(notification);

        cancelled.ShouldBeTrue();
        notification.Cancel.ShouldBeTrue();
        notification.CancelReason.ShouldBe("Blocked by sync validator");
        log.ShouldBe(["CancellingSync:200"]);
    }

    [Fact]
    public async Task PublishCancelableAsync_ReturnsTrueImmediately_WhenAlreadyCancelled()
    {
        var log = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(log);
        services.AddTransient<INotificationAsyncHandler<SampleCancelableNotification>, LateCancelableAsyncHandler>();

        await using var provider = services.BuildServiceProvider();
        var publisher = CreatePublisher(provider);
        var notification = new SampleCancelableNotification("payload");
        notification.CancelOperation("Pre-cancelled");

        var cancelled = await publisher.PublishCancelableAsync(notification);

        cancelled.ShouldBeTrue();
        log.ShouldBeEmpty();
    }

    [Fact]
    public async Task PublishCancelableAsync_ShortCircuitsEvenIfHandlerCancelsAndThenThrows()
    {
        var log = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(log);
        services.AddTransient<INotificationAsyncHandler<SampleCancelableNotification>, CancelThenThrowAsyncHandler>(); // 100
        services.AddTransient<INotificationAsyncHandler<SampleCancelableNotification>, LateCancelableAsyncHandler>();  // 1500

        await using var provider = services.BuildServiceProvider();
        var publisher = CreatePublisher(provider);
        var notification = new SampleCancelableNotification("payload");

        var cancelled = await publisher.PublishCancelableAsync(notification);

        cancelled.ShouldBeTrue();
        notification.CancelReason.ShouldBe("Cancelled before throwing");
        log.ShouldBe(["CancelThenThrow:100"]);
    }

    [Fact]
    public async Task PublishCancelableAsync_PropagatesCallerCancellation_InsteadOfReturningFalse()
    {
        var services = new ServiceCollection();
        services.AddTransient<INotificationAsyncHandler<SampleCancelableNotification>, TokenHonoringCancelableHandler>();

        await using var provider = services.BuildServiceProvider();
        var publisher = CreatePublisher(provider);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(
            () => publisher.PublishCancelableAsync(new SampleCancelableNotification("payload"), cts.Token));
    }

    [Fact]
    public async Task PublishCancelableAsync_IsolatesInternalTimeoutOperationCanceledException_WhenCallerNotCancelled()
    {
        var log = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(log);
        services.AddTransient<INotificationAsyncHandler<SampleCancelableNotification>, InternalTimeoutThrowingHandler>(); // 100
        services.AddTransient<INotificationAsyncHandler<SampleCancelableNotification>, LateCancelableAsyncHandler>();     // 1500

        await using var provider = services.BuildServiceProvider();
        var publisher = CreatePublisher(provider);

        var cancelled = await publisher.PublishCancelableAsync(new SampleCancelableNotification("payload"));

        cancelled.ShouldBeFalse();
        log.ShouldBe(["LateCancelableAsync:1500"]);
    }

    [Fact]
    public async Task S11_08_PublishCancelableAsync_FailClosedSecurityNotifications_CancelWhenHandlerThrows()
    {
        var services = new ServiceCollection();
        services.AddTransient<
            INotificationAsyncHandler<Merchello.Core.Protocols.Notifications.ProtocolWebhookSendingNotification>,
            ThrowingWebhookSendingHandler>();
        services.AddTransient<
            INotificationAsyncHandler<Merchello.Core.Notifications.CustomerNotifications.CustomerErasingNotification>,
            ThrowingCustomerErasingHandler>();
        services.AddTransient<
            INotificationAsyncHandler<Merchello.Core.Protocols.Notifications.ProtocolSessionCompletingNotification>,
            ThrowingSessionCompletingHandler>();

        await using var provider = services.BuildServiceProvider();
        var publisher = CreatePublisher(provider);

        var webhookNotification = new Merchello.Core.Protocols.Notifications.ProtocolWebhookSendingNotification(
            "{}", "https://agent.example.com/hook", "order.created", "ucp");
        var webhookCancelled = await publisher.PublishCancelableAsync(webhookNotification);
        webhookCancelled.ShouldBeTrue();
        webhookNotification.Cancel.ShouldBeTrue();
        webhookNotification.CancelReason.ShouldNotBeNullOrWhiteSpace();

        var erasingNotification = new Merchello.Core.Notifications.CustomerNotifications.CustomerErasingNotification(
            new Merchello.Core.Customers.Models.Customer { Email = "test@example.com" },
            new Merchello.Core.Customers.Services.Parameters.EraseCustomerParameters
            {
                CustomerId = Guid.NewGuid(),
                Reason = "GDPR Art. 17 erasure request"
            });
        var erasingCancelled = await publisher.PublishCancelableAsync(erasingNotification);
        erasingCancelled.ShouldBeTrue();
        erasingNotification.Cancel.ShouldBeTrue();

        var completingNotification = new Merchello.Core.Protocols.Notifications.ProtocolSessionCompletingNotification(
            "sess-1", new { }, "ucp", null);
        var completingCancelled = await publisher.PublishCancelableAsync(completingNotification);
        completingCancelled.ShouldBeTrue();
        completingNotification.Cancel.ShouldBeTrue();
    }

    private sealed class ThrowingWebhookSendingHandler
        : INotificationAsyncHandler<Merchello.Core.Protocols.Notifications.ProtocolWebhookSendingNotification>
    {
        public Task HandleAsync(
            Merchello.Core.Protocols.Notifications.ProtocolWebhookSendingNotification notification,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("Webhook egress policy check crashed");
    }

    private sealed class ThrowingCustomerErasingHandler
        : INotificationAsyncHandler<Merchello.Core.Notifications.CustomerNotifications.CustomerErasingNotification>
    {
        public Task HandleAsync(
            Merchello.Core.Notifications.CustomerNotifications.CustomerErasingNotification notification,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("Legal hold service unavailable");
    }

    private sealed class ThrowingSessionCompletingHandler
        : INotificationAsyncHandler<Merchello.Core.Protocols.Notifications.ProtocolSessionCompletingNotification>
    {
        public Task HandleAsync(
            Merchello.Core.Protocols.Notifications.ProtocolSessionCompletingNotification notification,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("Fraud check service unavailable");
    }

    private static MerchelloNotificationPublisher CreatePublisher(IServiceProvider provider)
        => new(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<MerchelloNotificationPublisher>.Instance);

    private sealed class SampleNotification(string value) : MerchelloNotification
    {
        public string Value { get; } = value;
    }

    private sealed class SampleCancelableNotification(string value) : MerchelloCancelableNotification<string>(value);

    [NotificationHandlerPriority(100)]
    private sealed class ValidationAsyncHandler(List<string> log) : INotificationAsyncHandler<SampleNotification>
    {
        public Task HandleAsync(SampleNotification notification, CancellationToken cancellationToken)
        {
            log.Add("ValidationAsync:100");
            return Task.CompletedTask;
        }
    }

    [NotificationHandlerPriority(500)]
    private sealed class EarlySyncHandler(List<string> log) : INotificationHandler<SampleNotification>
    {
        public void Handle(SampleNotification notification) => log.Add("EarlySync:500");
    }

    private sealed class DefaultAsyncHandler(List<string> log) : INotificationAsyncHandler<SampleNotification>
    {
        public Task HandleAsync(SampleNotification notification, CancellationToken cancellationToken)
        {
            log.Add("DefaultAsync:1000");
            return Task.CompletedTask;
        }
    }

    private sealed class DefaultSyncHandler(List<string> log) : INotificationHandler<SampleNotification>
    {
        public void Handle(SampleNotification notification) => log.Add("DefaultSync:1000");
    }

    [NotificationHandlerPriority(2000)]
    private sealed class LateAsyncHandler(List<string> log) : INotificationAsyncHandler<SampleNotification>
    {
        public Task HandleAsync(SampleNotification notification, CancellationToken cancellationToken)
        {
            log.Add("LateAsync:2000");
            return Task.CompletedTask;
        }
    }

    [NotificationHandlerPriority(2050)]
    private sealed class StateProducerHandler : INotificationAsyncHandler<SampleNotification>
    {
        public Task HandleAsync(SampleNotification notification, CancellationToken cancellationToken)
        {
            notification.State["producer"] = "enriched";
            return Task.CompletedTask;
        }
    }

    [NotificationHandlerPriority(2100)]
    private sealed class StateConsumerSyncHandler : INotificationHandler<SampleNotification>
    {
        public void Handle(SampleNotification notification)
        {
            notification.State["consumerSaw"] = notification.State.TryGetValue("producer", out var val) ? val : null;
        }
    }

    [NotificationHandlerPriority(100)]
    private sealed class ThrowingAsyncHandler : INotificationAsyncHandler<SampleNotification>
    {
        public Task HandleAsync(SampleNotification notification, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Async boom");
    }

    [NotificationHandlerPriority(200)]
    private sealed class ThrowingSyncHandler : INotificationHandler<SampleNotification>
    {
        public void Handle(SampleNotification notification)
            => throw new InvalidOperationException("Sync boom");
    }

    private sealed class CancellationObservingAsyncHandler(List<string> log) : INotificationAsyncHandler<SampleNotification>
    {
        public Task HandleAsync(SampleNotification notification, CancellationToken cancellationToken)
        {
            log.Add($"ObservedTokenCancelled:{cancellationToken.IsCancellationRequested}");
            return Task.CompletedTask;
        }
    }

    private sealed class AsyncDisposableTracker
    {
        public int DisposedAsyncCount { get; set; }
    }

    private sealed class AsyncOnlyScopedDependency(AsyncDisposableTracker tracker) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            tracker.DisposedAsyncCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AsyncDependencyConsumingHandler(AsyncOnlyScopedDependency dependency) : INotificationAsyncHandler<SampleNotification>
    {
        public Task HandleAsync(SampleNotification notification, CancellationToken cancellationToken)
        {
            _ = dependency;
            return Task.CompletedTask;
        }
    }

    [NotificationHandlerPriority(200)]
    private sealed class CancellingSyncHandler(List<string> log) : INotificationHandler<SampleCancelableNotification>
    {
        public void Handle(SampleCancelableNotification notification)
        {
            log.Add("CancellingSync:200");
            notification.CancelOperation("Blocked by sync validator");
        }
    }

    [NotificationHandlerPriority(100)]
    private sealed class CancelThenThrowAsyncHandler(List<string> log) : INotificationAsyncHandler<SampleCancelableNotification>
    {
        public Task HandleAsync(SampleCancelableNotification notification, CancellationToken cancellationToken)
        {
            log.Add("CancelThenThrow:100");
            notification.CancelOperation("Cancelled before throwing");
            throw new InvalidOperationException("Exploded after cancelling");
        }
    }

    [NotificationHandlerPriority(1500)]
    private sealed class LateCancelableAsyncHandler(List<string> log) : INotificationAsyncHandler<SampleCancelableNotification>
    {
        public Task HandleAsync(SampleCancelableNotification notification, CancellationToken cancellationToken)
        {
            log.Add("LateCancelableAsync:1500");
            return Task.CompletedTask;
        }
    }

    private sealed class TokenHonoringCancelableHandler : INotificationAsyncHandler<SampleCancelableNotification>
    {
        public Task HandleAsync(SampleCancelableNotification notification, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    [NotificationHandlerPriority(100)]
    private sealed class InternalTimeoutThrowingHandler : INotificationAsyncHandler<SampleCancelableNotification>
    {
        public Task HandleAsync(SampleCancelableNotification notification, CancellationToken cancellationToken)
            => throw new OperationCanceledException("Internal HTTP timeout");
    }
}
