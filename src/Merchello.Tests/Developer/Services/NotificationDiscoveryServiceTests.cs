using Merchello.Core.Developer.Services;
using Merchello.Core.ExchangeRates.Notifications;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Order;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Xunit;

namespace Merchello.Tests.Developer.Services;

/// <summary>
/// Unit tests for NotificationDiscoveryService.
/// Tests notification type discovery, handler resolution (async and sync), domain extraction,
/// priority categorization, instance-scoped caching, and descriptor-based discovery.
/// </summary>
public class NotificationDiscoveryServiceTests
{
    [Fact]
    public async Task GetNotificationMetadataAsync_ReturnsResult_WithDiscoveredNotifications()
    {
        await using var serviceProvider = CreateMockServiceProvider();
        using var service = new NotificationDiscoveryService(serviceProvider);

        var result = await service.GetNotificationMetadataAsync();

        result.ShouldNotBeNull();
        result.TotalNotifications.ShouldBeGreaterThan(0);
        result.Domains.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_GroupsNotificationsByDomain()
    {
        await using var serviceProvider = CreateMockServiceProvider();
        using var service = new NotificationDiscoveryService(serviceProvider);

        var result = await service.GetNotificationMetadataAsync();

        result.Domains.ShouldNotBeEmpty();
        foreach (var domain in result.Domains)
        {
            domain.Domain.ShouldNotBeNullOrWhiteSpace();
            domain.Notifications.ShouldNotBeEmpty();
        }
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_IdentifiesCancelableNotifications()
    {
        await using var serviceProvider = CreateMockServiceProvider();
        using var service = new NotificationDiscoveryService(serviceProvider);

        var result = await service.GetNotificationMetadataAsync();

        var allNotifications = result.Domains.SelectMany(d => d.Notifications).ToList();
        allNotifications.ShouldContain(n => n.IsCancelable);
        allNotifications.ShouldContain(n => !n.IsCancelable);
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_CachesResultsPerInstance_WithoutLeakingAcrossContainers()
    {
        var emptyServices = new ServiceCollection();
        await using var emptyProvider = emptyServices.BuildServiceProvider();
        using var emptyService = new NotificationDiscoveryService(emptyProvider);

        var populatedServices = new ServiceCollection();
        populatedServices.AddTransient<INotificationAsyncHandler<OrderCreatedNotification>, ValidationPriorityOrderHandler>();
        await using var populatedProvider = populatedServices.BuildServiceProvider();
        using var populatedService = new NotificationDiscoveryService(populatedProvider);

        var emptyResult1 = await emptyService.GetNotificationMetadataAsync();
        var emptyResult2 = await emptyService.GetNotificationMetadataAsync();
        var populatedResult = await populatedService.GetNotificationMetadataAsync();

        emptyResult1.ShouldBeSameAs(emptyResult2);
        emptyResult1.TotalHandlers.ShouldBe(0);
        populatedResult.TotalHandlers.ShouldBe(1);
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_ExtractsExchangeRatesDomain_InsteadOfOther()
    {
        await using var serviceProvider = CreateMockServiceProvider();
        using var service = new NotificationDiscoveryService(serviceProvider);

        var result = await service.GetNotificationMetadataAsync();

        var domains = result.Domains.Select(d => d.Domain).ToList();
        domains.ShouldContain("ExchangeRates");

        var fxDomain = result.Domains.Single(d => d.Domain == "ExchangeRates");
        var fxTypes = fxDomain.Notifications.Select(n => n.TypeName).ToList();
        fxTypes.ShouldContain(nameof(ExchangeRatesRefreshedNotification));
        fxTypes.ShouldContain(nameof(ExchangeRateFetchFailedNotification));
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_DiscoversAsyncAndSyncHandlersInPriorityOrder_AndCategorizesPriority500AsValidation()
    {
        var services = new ServiceCollection();
        services.AddTransient<INotificationHandler<OrderCreatedNotification>, EarlyProcessingSyncOrderHandler>(); // 501
        services.AddTransient<INotificationAsyncHandler<OrderCreatedNotification>, ValidationPriorityOrderHandler>(); // 500
        services.AddTransient<INotificationHandler<OrderCreatedNotification>, ValidationSyncOrderHandler>(); // 500
        var descriptors = new NotificationServiceDescriptors(services);

        await using var provider = services.BuildServiceProvider();
        using var service = new NotificationDiscoveryService(provider, serviceDescriptors: descriptors);

        var result = await service.GetNotificationMetadataAsync();

        var orderCreated = result.Domains
            .SelectMany(d => d.Notifications)
            .Single(n => n.TypeName == nameof(OrderCreatedNotification));

        orderCreated.HasHandlers.ShouldBeTrue();
        orderCreated.Handlers.Count.ShouldBe(3);

        orderCreated.Handlers[0].TypeName.ShouldBe(nameof(ValidationPriorityOrderHandler));
        orderCreated.Handlers[0].Priority.ShouldBe(500);
        orderCreated.Handlers[0].PriorityCategory.ShouldBe("Validation");
        orderCreated.Handlers[0].ExecutionOrder.ShouldBe(1);
        orderCreated.Handlers[0].HasDuplicatePriority.ShouldBeTrue();

        orderCreated.Handlers[1].TypeName.ShouldBe(nameof(ValidationSyncOrderHandler));
        orderCreated.Handlers[1].Priority.ShouldBe(500);
        orderCreated.Handlers[1].PriorityCategory.ShouldBe("Validation");
        orderCreated.Handlers[1].ExecutionOrder.ShouldBe(2);
        orderCreated.Handlers[1].HasDuplicatePriority.ShouldBeTrue();

        orderCreated.Handlers[2].TypeName.ShouldBe(nameof(EarlyProcessingSyncOrderHandler));
        orderCreated.Handlers[2].Priority.ShouldBe(501);
        orderCreated.Handlers[2].PriorityCategory.ShouldBe("Early Processing");
        orderCreated.Handlers[2].ExecutionOrder.ShouldBe(3);
        orderCreated.Handlers[2].HasDuplicatePriority.ShouldBeFalse();
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_WithServiceDescriptors_InspectsWithoutInstantiatingHandlers()
    {
        var services = new ServiceCollection();
        // Deliberately do NOT register IUnregisteredDependency — Tier 1 descriptor inspection must not construct it
        services.AddTransient<INotificationAsyncHandler<OrderCreatedNotification>, UnconstructibleOrderHandler>();
        var descriptors = new NotificationServiceDescriptors(services);

        await using var provider = services.BuildServiceProvider();
        using var service = new NotificationDiscoveryService(provider, serviceDescriptors: descriptors);

        var result = await service.GetNotificationMetadataAsync();

        var orderCreated = result.Domains
            .SelectMany(d => d.Notifications)
            .Single(n => n.TypeName == nameof(OrderCreatedNotification));

        orderCreated.Handlers.Count.ShouldBe(1);
        orderCreated.Handlers[0].TypeName.ShouldBe(nameof(UnconstructibleOrderHandler));
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_Tier1FactoryProbe_DoesNotDisposeForwardedSingleton()
    {
        var services = new ServiceCollection();
        services.AddSingleton<DisposableSingletonOrderHandler>();
        services.AddTransient<INotificationAsyncHandler<OrderCreatedNotification>>(
            sp => sp.GetRequiredService<DisposableSingletonOrderHandler>());
        var descriptors = new NotificationServiceDescriptors(services);

        await using var provider = services.BuildServiceProvider();
        using var service = new NotificationDiscoveryService(provider, serviceDescriptors: descriptors);

        var result = await service.GetNotificationMetadataAsync();
        var singleton = provider.GetRequiredService<DisposableSingletonOrderHandler>();

        singleton.IsDisposed.ShouldBeFalse();
        var orderCreated = result.Domains
            .SelectMany(d => d.Notifications)
            .Single(n => n.TypeName == nameof(OrderCreatedNotification));
        orderCreated.Handlers.ShouldContain(h => h.TypeName == nameof(DisposableSingletonOrderHandler));
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_Tier3Fallback_DoesNotFabricateUnregisteredHandlers()
    {
        var services = new ServiceCollection();
        // Register a broken handler WITHOUT NotificationServiceDescriptors so Tier 2 throws and enters Tier 3
        services.AddTransient<INotificationAsyncHandler<OrderCreatedNotification>, UnconstructibleOrderHandler>();

        await using var provider = services.BuildServiceProvider();
        using var service = new NotificationDiscoveryService(provider);

        var result = await service.GetNotificationMetadataAsync();

        var orderCreated = result.Domains
            .SelectMany(d => d.Notifications)
            .Single(n => n.TypeName == nameof(OrderCreatedNotification));

        // Must NOT fabricate unregistered classes like ValidationPriorityOrderHandler via ActivatorUtilities
        orderCreated.Handlers.ShouldNotContain(h => h.TypeName == nameof(ValidationPriorityOrderHandler));
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_Tier1_IgnoresKeyedServiceDescriptorsWithoutThrowing()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<INotificationAsyncHandler<OrderCreatedNotification>, ValidationPriorityOrderHandler>("tenant-a");
        services.AddKeyedSingleton<ISingletonMarker>("tenant-b", (_, _) => new DisposableInterfaceSingletonHandler());
        services.AddTransient<INotificationAsyncHandler<OrderCreatedNotification>>(
            _ => new DisposableTransientProbeHandler());
        var descriptors = new NotificationServiceDescriptors(services);

        await using var provider = services.BuildServiceProvider();
        using var service = new NotificationDiscoveryService(provider, serviceDescriptors: descriptors);

        var result = await service.GetNotificationMetadataAsync();

        var orderCreated = result.Domains
            .SelectMany(d => d.Notifications)
            .Single(n => n.TypeName == nameof(OrderCreatedNotification));

        orderCreated.Handlers.Count.ShouldBe(1);
        orderCreated.Handlers[0].TypeName.ShouldBe(nameof(DisposableTransientProbeHandler));
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_Tier1_DiscoversOpenGenericHandlers_AndRespectsGenericConstraints()
    {
        var services = new ServiceCollection();
        services.AddTransient(typeof(INotificationAsyncHandler<>), typeof(OpenGenericAsyncAuditHandler<>));
        services.AddTransient(typeof(INotificationAsyncHandler<>), typeof(CancelableOnlyOpenGenericHandler<>));
        services.AddTransient(typeof(INotificationHandler<>), typeof(OpenGenericSyncAuditHandler<>));
        var descriptors = new NotificationServiceDescriptors(services);

        await using var provider = services.BuildServiceProvider();
        using var service = new NotificationDiscoveryService(provider, serviceDescriptors: descriptors);

        var result = await service.GetNotificationMetadataAsync();
        var allNotifications = result.Domains.SelectMany(d => d.Notifications).ToList();

        var orderCreated = allNotifications.Single(n => n.TypeName == nameof(OrderCreatedNotification));
        orderCreated.Handlers.ShouldContain(h => h.TypeName == typeof(OpenGenericAsyncAuditHandler<>).Name);
        orderCreated.Handlers.ShouldContain(h => h.TypeName == typeof(OpenGenericSyncAuditHandler<>).Name);
        orderCreated.Handlers.ShouldNotContain(h => h.TypeName == typeof(CancelableOnlyOpenGenericHandler<>).Name);

        var orderCreating = allNotifications.Single(n => n.TypeName == nameof(OrderCreatingNotification));
        orderCreating.Handlers.ShouldContain(h => h.TypeName == typeof(OpenGenericAsyncAuditHandler<>).Name);
        orderCreating.Handlers.ShouldContain(h => h.TypeName == typeof(CancelableOnlyOpenGenericHandler<>).Name);
        orderCreating.Handlers.ShouldContain(h => h.TypeName == typeof(OpenGenericSyncAuditHandler<>).Name);
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_Tier1_UsesConcreteFactoryReturnTypeWithoutInvokingFactory()
    {
        var factoryInvoked = false;
        Func<IServiceProvider, ValidationPriorityOrderHandler> concreteFactory = _ =>
        {
            factoryInvoked = true;
            throw new InvalidOperationException("Factory with concrete return type should not be invoked.");
        };

        var services = new ServiceCollection();
        services.AddSingleton(typeof(INotificationAsyncHandler<OrderCreatedNotification>), concreteFactory);
        var descriptors = new NotificationServiceDescriptors(services);

        await using var provider = services.BuildServiceProvider();
        using var service = new NotificationDiscoveryService(provider, serviceDescriptors: descriptors);

        var result = await service.GetNotificationMetadataAsync();

        factoryInvoked.ShouldBeFalse();
        var orderCreated = result.Domains
            .SelectMany(d => d.Notifications)
            .Single(n => n.TypeName == nameof(OrderCreatedNotification));
        orderCreated.Handlers.ShouldHaveSingleItem().TypeName.ShouldBe(nameof(ValidationPriorityOrderHandler));
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_Tier1_SingletonFactory_ResolvesViaRootWithoutCaptiveScopeOrOrphanLeak()
    {
        var invocations = 0;
        var services = new ServiceCollection();
        services.AddSingleton<INotificationAsyncHandler<OrderCreatedNotification>>(_ =>
        {
            invocations++;
            return new DisposableSingletonOrderHandler();
        });
        var descriptors = new NotificationServiceDescriptors(services);

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var service = new NotificationDiscoveryService(provider, serviceDescriptors: descriptors);

        var result = await service.GetNotificationMetadataAsync();
        var resolved = provider.GetRequiredService<INotificationAsyncHandler<OrderCreatedNotification>>()
            .ShouldBeOfType<DisposableSingletonOrderHandler>();

        invocations.ShouldBe(1);
        resolved.IsDisposed.ShouldBeFalse();

        var orderCreated = result.Domains
            .SelectMany(d => d.Notifications)
            .Single(n => n.TypeName == nameof(OrderCreatedNotification));
        orderCreated.Handlers.ShouldHaveSingleItem().TypeName.ShouldBe(nameof(DisposableSingletonOrderHandler));
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_Tier1_MixedLifetimeSingletonFactory_UsesRootProviderAndDisposesProbeOrphan()
    {
        var createdOrphans = new List<DisposableSingletonOrderHandler>();
        var services = new ServiceCollection();
        services.AddScoped<ScopedDependency>();
        services.AddTransient<INotificationAsyncHandler<OrderCreatedNotification>, ValidationPriorityOrderHandler>();
        services.AddSingleton<INotificationAsyncHandler<OrderCreatedNotification>>(sp =>
        {
            // Confirm root provider is passed (never a probe scope): resolving a scoped dep must throw under ValidateScopes
            Should.Throw<InvalidOperationException>(() => sp.GetRequiredService<ScopedDependency>());
            var orphan = new DisposableSingletonOrderHandler();
            createdOrphans.Add(orphan);
            return orphan;
        });
        var descriptors = new NotificationServiceDescriptors(services);

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var service = new NotificationDiscoveryService(provider, serviceDescriptors: descriptors);

        var result = await service.GetNotificationMetadataAsync();

        var orderCreated = result.Domains
            .SelectMany(d => d.Notifications)
            .Single(n => n.TypeName == nameof(OrderCreatedNotification));
        orderCreated.Handlers.ShouldContain(h => h.TypeName == nameof(ValidationPriorityOrderHandler));
        orderCreated.Handlers.ShouldContain(h => h.TypeName == nameof(DisposableSingletonOrderHandler));

        createdOrphans.ShouldHaveSingleItem().IsDisposed.ShouldBeTrue();
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_Tier1_InterfaceRegisteredSingletonAndScopedFactories_PreserveSingletonAndDisposeScopedOnce()
    {
        var trackedScopedInstances = new List<CountingDisposableScopedHandler>();

        var services = new ServiceCollection();
        services.AddSingleton<ISingletonMarker>(_ => new DisposableInterfaceSingletonHandler());
        services.AddScoped<CountingDisposableScopedHandler>();
        services.AddTransient<INotificationAsyncHandler<OrderCreatedNotification>>(
            sp => (INotificationAsyncHandler<OrderCreatedNotification>)sp.GetRequiredService<ISingletonMarker>());
        services.AddTransient<INotificationAsyncHandler<OrderCreatedNotification>>(sp =>
        {
            var scoped = sp.GetRequiredService<CountingDisposableScopedHandler>();
            trackedScopedInstances.Add(scoped);
            return scoped;
        });
        var descriptors = new NotificationServiceDescriptors(services);

        await using var provider = services.BuildServiceProvider();
        using var service = new NotificationDiscoveryService(provider, serviceDescriptors: descriptors);

        var result = await service.GetNotificationMetadataAsync();
        var liveSingleton = provider.GetRequiredService<ISingletonMarker>()
            .ShouldBeOfType<DisposableInterfaceSingletonHandler>();

        liveSingleton.IsDisposed.ShouldBeFalse();
        trackedScopedInstances.ShouldHaveSingleItem().DisposeCount.ShouldBe(1);

        var orderCreated = result.Domains
            .SelectMany(d => d.Notifications)
            .Single(n => n.TypeName == nameof(OrderCreatedNotification));
        orderCreated.Handlers.ShouldContain(h => h.TypeName == nameof(DisposableInterfaceSingletonHandler));
        orderCreated.Handlers.ShouldContain(h => h.TypeName == nameof(CountingDisposableScopedHandler));
    }

    [Fact]
    public async Task GetNotificationMetadataAsync_NotificationInfoHasRequiredFields()
    {
        await using var serviceProvider = CreateMockServiceProvider();
        using var service = new NotificationDiscoveryService(serviceProvider);

        var result = await service.GetNotificationMetadataAsync();

        var allNotifications = result.Domains.SelectMany(d => d.Notifications).ToList();
        foreach (var notification in allNotifications)
        {
            notification.TypeName.ShouldNotBeNullOrWhiteSpace();
            notification.FullTypeName.ShouldNotBeNullOrWhiteSpace();
            notification.Domain.ShouldNotBeNullOrWhiteSpace();
            notification.Handlers.ShouldNotBeNull();
        }
    }

    private static ServiceProvider CreateMockServiceProvider()
    {
        var services = new ServiceCollection();
        return services.BuildServiceProvider();
    }

    public interface IUnregisteredDependency;

    [NotificationHandlerPriority(500)]
    public sealed class ValidationPriorityOrderHandler : INotificationAsyncHandler<OrderCreatedNotification>
    {
        public Task HandleAsync(OrderCreatedNotification notification, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    [NotificationHandlerPriority(500)]
    public sealed class ValidationSyncOrderHandler : INotificationHandler<OrderCreatedNotification>
    {
        public void Handle(OrderCreatedNotification notification)
        {
        }
    }

    [NotificationHandlerPriority(501)]
    public sealed class EarlyProcessingSyncOrderHandler : INotificationHandler<OrderCreatedNotification>
    {
        public void Handle(OrderCreatedNotification notification)
        {
        }
    }

    public sealed class DisposableSingletonOrderHandler : INotificationAsyncHandler<OrderCreatedNotification>, IDisposable
    {
        public bool IsDisposed { get; private set; }

        public Task HandleAsync(OrderCreatedNotification notification, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public void Dispose() => IsDisposed = true;
    }

    public sealed class UnconstructibleOrderHandler(IUnregisteredDependency missing) : INotificationAsyncHandler<OrderCreatedNotification>
    {
        public Task HandleAsync(OrderCreatedNotification notification, CancellationToken cancellationToken)
        {
            _ = missing;
            return Task.CompletedTask;
        }
    }

    public interface ISingletonMarker;

    public sealed class ScopedDependency;

    public sealed class DisposableInterfaceSingletonHandler : ISingletonMarker, INotificationAsyncHandler<OrderCreatedNotification>, IDisposable
    {
        public bool IsDisposed { get; private set; }

        public Task HandleAsync(OrderCreatedNotification notification, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public void Dispose() => IsDisposed = true;
    }

    public sealed class CountingDisposableScopedHandler : INotificationAsyncHandler<OrderCreatedNotification>, IDisposable
    {
        public int DisposeCount { get; private set; }

        public Task HandleAsync(OrderCreatedNotification notification, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public void Dispose() => DisposeCount++;
    }

    public sealed class DisposableTransientProbeHandler : INotificationAsyncHandler<OrderCreatedNotification>, IDisposable
    {
        public bool IsDisposed { get; private set; }

        public Task HandleAsync(OrderCreatedNotification notification, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public void Dispose() => IsDisposed = true;
    }

    public sealed class OpenGenericAsyncAuditHandler<TNotification> : INotificationAsyncHandler<TNotification>
        where TNotification : INotification
    {
        public Task HandleAsync(TNotification notification, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    public sealed class CancelableOnlyOpenGenericHandler<TNotification> : INotificationAsyncHandler<TNotification>
        where TNotification : ICancelableNotification
    {
        public Task HandleAsync(TNotification notification, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    public sealed class OpenGenericSyncAuditHandler<TNotification> : INotificationHandler<TNotification>
        where TNotification : INotification
    {
        public void Handle(TNotification notification)
        {
        }
    }
}
