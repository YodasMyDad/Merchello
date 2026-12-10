using System.Collections.Concurrent;
using System.Reflection;
using Merchello.Core.Developer.Dtos;
using Merchello.Core.Developer.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Base;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;

namespace Merchello.Core.Developer.Services;

/// <summary>
/// Discovers notification types and their registered async and sync handlers via reflection and DI.
/// Results are cached per service instance since notification registration is static at runtime.
/// </summary>
public class NotificationDiscoveryService(
    IServiceProvider serviceProvider,
    ILogger<NotificationDiscoveryService>? logger = null,
    NotificationServiceDescriptors? serviceDescriptors = null) : INotificationDiscoveryService, IDisposable
{
    private static readonly ConcurrentDictionary<Type, int> PriorityCache = new();
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private volatile NotificationDiscoveryResultDto? _cachedResult;

    public async Task<NotificationDiscoveryResultDto> GetNotificationMetadataAsync(CancellationToken ct = default)
    {
        var cached = _cachedResult;
        if (cached != null)
        {
            return cached;
        }

        await _cacheLock.WaitAsync(ct);
        try
        {
            cached = _cachedResult;
            if (cached != null)
            {
                return cached;
            }

            var (discovered, hadResolutionFailure) = await DiscoverNotificationsAsync(ct);
            if (!hadResolutionFailure)
            {
                _cachedResult = discovered;
            }

            return discovered;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public void Dispose()
    {
        _cacheLock.Dispose();
    }

    private async Task<(NotificationDiscoveryResultDto Result, bool HadResolutionFailure)> DiscoverNotificationsAsync(CancellationToken ct)
    {
        var hadResolutionFailure = false;

        // Find all MerchelloNotification subclasses across Merchello, plugins, and host assemblies
        var coreAssemblyName = typeof(MerchelloNotification).Assembly.GetName().Name;
        var loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies();
        var notificationTypes = loadedAssemblies
            .Where(a => !a.IsDynamic && IsCandidateNotificationAssembly(a, coreAssemblyName))
            .SelectMany(SafeGetExportedTypes)
            .Where(t => t.IsClass && !t.IsAbstract && IsNotificationType(t))
            .Distinct()
            .OrderBy(t => t.Name)
            .ToList();

        // Lazily compute candidate handler implementations only if a DI resolution failure occurs
        Dictionary<Type, List<Type>>? candidateHandlersByInterface = null;

        // Group by domain and build result
        var groups = new Dictionary<string, NotificationDomainGroupDto>();
        var totalHandlers = 0;

        foreach (var notificationType in notificationTypes)
        {
            ct.ThrowIfCancellationRequested();

            var domain = ExtractDomain(notificationType);
            var (handlers, notificationHadFailure) = await FindHandlersForNotificationAsync(
                notificationType,
                () => candidateHandlersByInterface ??= BuildCandidateHandlerMap(loadedAssemblies));

            if (notificationHadFailure)
            {
                hadResolutionFailure = true;
            }

            totalHandlers += handlers.Count;

            var notificationInfo = new NotificationInfoDto
            {
                TypeName = notificationType.Name,
                FullTypeName = notificationType.FullName ?? notificationType.Name,
                Domain = domain,
                IsCancelable = IsCancelableNotification(notificationType),
                Handlers = handlers,
                HasHandlers = handlers.Count > 0
            };

            if (!groups.TryGetValue(domain, out var group))
            {
                group = new NotificationDomainGroupDto
                {
                    Domain = domain,
                    Notifications = []
                };
                groups[domain] = group;
            }

            group.Notifications.Add(notificationInfo);
        }

        var result = new NotificationDiscoveryResultDto
        {
            Domains = groups.Values.OrderBy(g => g.Domain).ToList(),
            TotalNotifications = notificationTypes.Count,
            TotalHandlers = totalHandlers
        };

        return (result, hadResolutionFailure);
    }

    private static bool IsCandidateNotificationAssembly(Assembly assembly, string? coreAssemblyName)
    {
        var name = assembly.GetName().Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (name.StartsWith("Merchello", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("System", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("netstandard", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(coreAssemblyName))
        {
            return false;
        }

        try
        {
            return assembly.GetReferencedAssemblies()
                .Any(r => string.Equals(r.Name, coreAssemblyName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private static IEnumerable<Type> SafeGetExportedTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t != null)!;
        }
        catch
        {
            return [];
        }
    }

    private static Dictionary<Type, List<Type>> BuildCandidateHandlerMap(Assembly[] assemblies)
    {
        var map = new Dictionary<Type, List<Type>>();

        foreach (var assembly in assemblies)
        {
            if (assembly.IsDynamic)
            {
                continue;
            }

            foreach (var type in SafeGetExportedTypes(assembly))
            {
                if (!type.IsClass || type.IsAbstract || type.IsGenericTypeDefinition)
                {
                    continue;
                }

                Type[] interfaces;
                try
                {
                    interfaces = type.GetInterfaces();
                }
                catch
                {
                    continue;
                }

                foreach (var iface in interfaces)
                {
                    if (!iface.IsGenericType)
                    {
                        continue;
                    }

                    var genericDef = iface.GetGenericTypeDefinition();
                    if (genericDef != typeof(INotificationAsyncHandler<>) &&
                        genericDef != typeof(INotificationHandler<>))
                    {
                        continue;
                    }

                    if (!map.TryGetValue(iface, out var list))
                    {
                        list = [];
                        map[iface] = list;
                    }

                    list.Add(type);
                }
            }
        }

        return map;
    }

    private static bool IsNotificationType(Type type)
    {
        return typeof(MerchelloNotification).IsAssignableFrom(type);
    }

    private static bool IsCancelableNotification(Type type)
    {
        return typeof(ICancelableNotification).IsAssignableFrom(type);
    }

    private async Task<(List<NotificationHandlerInfoDto> Handlers, bool HadResolutionFailure)> FindHandlersForNotificationAsync(
        Type notificationType,
        Func<Dictionary<Type, List<Type>>> getCandidateHandlersByInterface)
    {
        var hadResolutionFailure = false;

        // Match MerchelloNotificationPublisher's resolution order: async handlers first, then sync handlers,
        // before stable-sorting by [NotificationHandlerPriority].
        var handlerInterfaceEntries = new[]
        {
            (ClosedInterface: typeof(INotificationAsyncHandler<>).MakeGenericType(notificationType), OpenGeneric: typeof(INotificationAsyncHandler<>)),
            (ClosedInterface: typeof(INotificationHandler<>).MakeGenericType(notificationType), OpenGeneric: typeof(INotificationHandler<>))
        };

        var handlerTypes = new List<Type>();

        // Tier 1: Inspect DI service descriptors directly (via NotificationServiceDescriptors or IServiceCollection)
        // without instantiating handlers or failing all handlers when one handler cannot be constructed.
        var serviceCollection = serviceDescriptors?.Services ?? serviceProvider.GetService<IServiceCollection>();
        if (serviceCollection != null)
        {
            AsyncServiceScope? probeScope = null;
            try
            {
                foreach (var (handlerInterfaceType, openGenericType) in handlerInterfaceEntries)
                {
                    var matchingDescriptors = serviceCollection
                        .Where(d => !d.IsKeyedService &&
                                    (d.ServiceType == handlerInterfaceType ||
                                     (d.ServiceType == openGenericType && d.ImplementationType is { IsGenericTypeDefinition: true })))
                        .ToList();

                    if (matchingDescriptors.Count == 0)
                    {
                        continue;
                    }

                    // If every matching descriptor is a singleton and at least one requires evaluating an opaque
                    // factory delegate, resolve via the root container first so the container owns & caches singletons
                    // instead of creating orphan instances.
                    var hasOpaqueSingletonFactory = matchingDescriptors.Any(d =>
                        d.Lifetime == ServiceLifetime.Singleton &&
                        d.ImplementationFactory != null &&
                        !TryGetConcreteFactoryReturnType(d.ImplementationFactory, handlerInterfaceType, out _));

                    if (hasOpaqueSingletonFactory && matchingDescriptors.All(d => d.Lifetime == ServiceLifetime.Singleton))
                    {
                        try
                        {
                            foreach (var handler in serviceProvider.GetServices(handlerInterfaceType))
                            {
                                if (handler != null)
                                {
                                    handlerTypes.Add(handler.GetType());
                                }
                            }

                            continue;
                        }
                        catch (Exception ex)
                        {
                            logger?.LogDebug(
                                ex,
                                "Root singleton resolution failed for {NotificationType}; falling back to per-descriptor inspection.",
                                notificationType.FullName ?? notificationType.Name);
                        }
                    }

                    foreach (var descriptor in matchingDescriptors)
                    {
                        if (descriptor.ServiceType == openGenericType)
                        {
                            if (descriptor.ImplementationType is { IsGenericTypeDefinition: true })
                            {
                                try
                                {
                                    var closedHandlerType = descriptor.ImplementationType.MakeGenericType(notificationType);
                                    if (handlerInterfaceType.IsAssignableFrom(closedHandlerType))
                                    {
                                        handlerTypes.Add(closedHandlerType);
                                    }
                                }
                                catch (ArgumentException)
                                {
                                    // Notification type does not satisfy the open-generic handler's generic constraints
                                }
                            }

                            continue;
                        }

                        if (descriptor.ImplementationType != null)
                        {
                            handlerTypes.Add(descriptor.ImplementationType);
                        }
                        else if (descriptor.ImplementationInstance != null)
                        {
                            handlerTypes.Add(descriptor.ImplementationInstance.GetType());
                        }
                        else if (descriptor.ImplementationFactory != null)
                        {
                            if (TryGetConcreteFactoryReturnType(descriptor.ImplementationFactory, handlerInterfaceType, out var concreteReturnType))
                            {
                                handlerTypes.Add(concreteReturnType!);
                                continue;
                            }

                            if (descriptor.Lifetime == ServiceLifetime.Singleton)
                            {
                                // Never pass a short-lived probeScope to a singleton factory (captive dependency risk).
                                try
                                {
                                    var instance = descriptor.ImplementationFactory(serviceProvider);
                                    if (instance != null)
                                    {
                                        var instanceType = instance.GetType();
                                        try
                                        {
                                            handlerTypes.Add(instanceType);
                                        }
                                        finally
                                        {
                                            if (!IsRegisteredAsSingleton(serviceCollection, instance, instanceType, descriptor) &&
                                                !IsCapturedByDelegate(descriptor.ImplementationFactory, instance))
                                            {
                                                await SafeDisposeProbeAsync(instance);
                                            }
                                        }
                                    }
                                }
                                catch (Exception ex)
                                {
                                    hadResolutionFailure = true;
                                    logger?.LogWarning(
                                        ex,
                                        "Failed to evaluate singleton notification handler factory for {NotificationType}.",
                                        notificationType.FullName ?? notificationType.Name);
                                }
                            }
                            else
                            {
                                probeScope ??= serviceProvider.CreateAsyncScope();
                                try
                                {
                                    var instance = descriptor.ImplementationFactory(probeScope.Value.ServiceProvider);
                                    if (instance != null)
                                    {
                                        var instanceType = instance.GetType();
                                        try
                                        {
                                            handlerTypes.Add(instanceType);
                                        }
                                        finally
                                        {
                                            if (!IsRegisteredAsSingleton(serviceCollection, instance, instanceType, descriptor) &&
                                                !IsRegisteredAsScoped(serviceCollection, instance, instanceType, descriptor) &&
                                                !IsCapturedByDelegate(descriptor.ImplementationFactory, instance))
                                            {
                                                await SafeDisposeProbeAsync(instance);
                                            }
                                        }
                                    }
                                }
                                catch (Exception ex)
                                {
                                    hadResolutionFailure = true;
                                    logger?.LogWarning(
                                        ex,
                                        "Failed to evaluate notification handler factory for {NotificationType}.",
                                        notificationType.FullName ?? notificationType.Name);
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                if (probeScope.HasValue)
                {
                    await probeScope.Value.DisposeAsync();
                }
            }

            return (BuildHandlerDtos(handlerTypes), hadResolutionFailure);
        }

        // Tier 2: Resolve all registered handlers from DI in a short-lived async scope.
        try
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            foreach (var (handlerInterfaceType, _) in handlerInterfaceEntries)
            {
                foreach (var handler in scope.ServiceProvider.GetServices(handlerInterfaceType))
                {
                    if (handler != null)
                    {
                        handlerTypes.Add(handler.GetType());
                    }
                }
            }

            return (BuildHandlerDtos(handlerTypes), false);
        }
        catch (Exception ex)
        {
            hadResolutionFailure = true;
            logger?.LogWarning(
                ex,
                "Failed to resolve all handlers for notification {NotificationType}. Falling back to concrete-type per-handler resolution; handlers registered solely via notification interfaces may not appear until the failing handler registration is fixed or NotificationServiceDescriptors is provided.",
                notificationType.FullName ?? notificationType.Name);
        }

        // Tier 3: Isolate handler resolution failures individually without fabricating unregistered handlers.
        var candidateMap = getCandidateHandlersByInterface();
        await using var fallbackScope = serviceProvider.CreateAsyncScope();

        foreach (var (handlerInterfaceType, _) in handlerInterfaceEntries)
        {
            if (!candidateMap.TryGetValue(handlerInterfaceType, out var candidates))
            {
                continue;
            }

            foreach (var candidateType in candidates)
            {
                try
                {
                    var resolved = fallbackScope.ServiceProvider.GetService(candidateType);
                    if (resolved != null)
                    {
                        handlerTypes.Add(resolved.GetType());
                    }
                }
                catch (Exception candidateEx)
                {
                    logger?.LogWarning(
                        candidateEx,
                        "Skipped notification handler {HandlerType} for {NotificationType} due to construction failure.",
                        candidateType.FullName ?? candidateType.Name,
                        notificationType.FullName ?? notificationType.Name);
                }
            }
        }

        return (BuildHandlerDtos(handlerTypes), hadResolutionFailure);
    }

    private static bool TryGetConcreteFactoryReturnType(
        Func<IServiceProvider, object> factory,
        Type handlerInterfaceType,
        out Type? concreteType)
    {
        var returnType = factory.Method.ReturnType;
        if (returnType.IsClass &&
            !returnType.IsAbstract &&
            !returnType.IsInterface &&
            handlerInterfaceType.IsAssignableFrom(returnType))
        {
            concreteType = returnType;
            return true;
        }

        concreteType = null;
        return false;
    }

    private static bool IsRegisteredAsSingleton(
        IServiceCollection serviceCollection,
        object instance,
        Type instanceType,
        ServiceDescriptor? excludingDescriptor = null)
        => IsRegisteredWithLifetime(serviceCollection, ServiceLifetime.Singleton, instance, instanceType, excludingDescriptor);

    private static bool IsRegisteredAsScoped(
        IServiceCollection serviceCollection,
        object instance,
        Type instanceType,
        ServiceDescriptor? excludingDescriptor = null)
        => IsRegisteredWithLifetime(serviceCollection, ServiceLifetime.Scoped, instance, instanceType, excludingDescriptor);

    private static bool IsRegisteredWithLifetime(
        IServiceCollection serviceCollection,
        ServiceLifetime lifetime,
        object instance,
        Type instanceType,
        ServiceDescriptor? excludingDescriptor)
    {
        return serviceCollection.Any(d =>
            !ReferenceEquals(d, excludingDescriptor) &&
            !d.IsKeyedService &&
            d.Lifetime == lifetime &&
            MatchesDescriptor(d, instance, instanceType));
    }

    private static bool MatchesDescriptor(ServiceDescriptor descriptor, object instance, Type instanceType)
    {
        if (descriptor.ImplementationInstance != null)
        {
            return ReferenceEquals(descriptor.ImplementationInstance, instance);
        }

        if (descriptor.ImplementationType != null)
        {
            return descriptor.ImplementationType == instanceType ||
                   (descriptor.ImplementationType.IsGenericTypeDefinition &&
                    instanceType.IsGenericType &&
                    instanceType.GetGenericTypeDefinition() == descriptor.ImplementationType);
        }

        return descriptor.ServiceType == instanceType ||
               (descriptor.ServiceType != typeof(object) && descriptor.ServiceType.IsAssignableFrom(instanceType));
    }

    private static bool IsCapturedByDelegate(Delegate factory, object instance)
    {
        var target = factory.Target;
        if (target == null)
        {
            return false;
        }

        if (ReferenceEquals(target, instance))
        {
            return true;
        }

        try
        {
            foreach (var field in target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (ReferenceEquals(field.GetValue(target), instance))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Conservative fallback: avoid disposing a potentially captured instance if closure inspection fails
            return true;
        }

        return false;
    }

    private static async Task SafeDisposeProbeAsync(object instance)
    {
        try
        {
            if (instance is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync();
            }
            else if (instance is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
        catch
        {
            // Ignore disposal errors from probe instance
        }
    }

    private static List<NotificationHandlerInfoDto> BuildHandlerDtos(IEnumerable<Type> handlerTypes)
    {
        var result = new List<NotificationHandlerInfoDto>();
        var executionOrder = 1;

        foreach (var handlerType in handlerTypes.OrderBy(GetHandlerPriority))
        {
            var priority = GetHandlerPriority(handlerType);

            result.Add(new NotificationHandlerInfoDto
            {
                TypeName = handlerType.Name,
                FullTypeName = handlerType.FullName ?? handlerType.Name,
                AssemblyName = GetExternalAssemblyName(handlerType),
                Priority = priority,
                PriorityCategory = GetPriorityCategory(priority),
                ExecutionOrder = executionOrder++
            });
        }

        // Detect handlers sharing the same priority within this notification
        var duplicatePriorities = result
            .GroupBy(h => h.Priority)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet();

        if (duplicatePriorities.Count > 0)
        {
            result = result.Select(h => h with
            {
                HasDuplicatePriority = duplicatePriorities.Contains(h.Priority)
            }).ToList();
        }

        return result;
    }

    private static int GetHandlerPriority(Type handlerType)
    {
        return PriorityCache.GetOrAdd(handlerType, type =>
        {
            var attribute = type.GetCustomAttribute<NotificationHandlerPriorityAttribute>();
            return attribute?.Priority ?? NotificationHandlerPriorityAttribute.DefaultPriority;
        });
    }

    private static string? GetExternalAssemblyName(Type handlerType)
    {
        var assemblyName = handlerType.Assembly.GetName().Name;

        // Only show assembly name for external handlers (not core Merchello)
        if (assemblyName != null &&
            !assemblyName.StartsWith("Merchello.Core", StringComparison.OrdinalIgnoreCase) &&
            !assemblyName.Equals("Merchello", StringComparison.OrdinalIgnoreCase))
        {
            return assemblyName;
        }

        return null;
    }

    private static string ExtractDomain(Type notificationType)
    {
        var ns = notificationType.Namespace ?? "";

        // Handle standard Merchello.Core.Notifications.{Domain} pattern
        // e.g., Merchello.Core.Notifications.Order -> "Order"
        if (ns.Contains(".Notifications."))
        {
            var parts = ns.Split('.');
            var notificationsIndex = Array.IndexOf(parts, "Notifications");
            if (notificationsIndex >= 0 && notificationsIndex < parts.Length - 1)
            {
                var domain = parts[notificationsIndex + 1];
                // Clean up common suffixes
                return domain.Replace("Notifications", "");
            }
        }

        // Handle feature-specific patterns
        // e.g., Merchello.Core.Fulfilment.Notifications -> "Fulfilment"
        var featurePatterns = new[]
        {
            ("Fulfilment", "Fulfilment"),
            ("DigitalProducts", "DigitalProducts"),
            ("ExchangeRates", "ExchangeRates"),
            ("Protocols", "Protocols"),
            ("Checkout", "Checkout"),
            ("Basket", "Basket")
        };

        foreach (var (pattern, domain) in featurePatterns)
        {
            if (ns.Contains($".{pattern}.", StringComparison.OrdinalIgnoreCase) ||
                ns.EndsWith($".{pattern}", StringComparison.OrdinalIgnoreCase))
            {
                return domain;
            }
        }

        // Fallback: try to extract from type name
        var typeName = notificationType.Name;
        if (typeName.EndsWith("Notification"))
        {
            // Try common prefixes
            var prefixes = new[] { "Order", "Invoice", "Payment", "Shipment", "Customer", "Product", "Discount", "Stock", "Checkout", "Basket" };
            foreach (var prefix in prefixes)
            {
                if (typeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return prefix;
            }
        }

        return "Other";
    }

    private static string GetPriorityCategory(int priority)
    {
        return priority switch
        {
            <= 500 => "Validation",
            < 1000 => "Early Processing",
            1000 => "Default",
            < 1500 => "Core Processing",
            < 2000 => "Business Rules",
            _ => "Late / External"
        };
    }
}
