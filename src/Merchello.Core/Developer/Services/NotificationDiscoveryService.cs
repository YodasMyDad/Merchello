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
/// Discovers notification types and their registered handlers via reflection and DI.
/// Results are cached since notification registration is static at runtime.
/// </summary>
public class NotificationDiscoveryService(
    IServiceProvider serviceProvider,
    ILogger<NotificationDiscoveryService>? logger = null) : INotificationDiscoveryService
{
    private static volatile NotificationDiscoveryResultDto? _cachedResult;
    private static readonly object CacheLock = new();
    private static readonly ConcurrentDictionary<Type, int> PriorityCache = new();

    public Task<NotificationDiscoveryResultDto> GetNotificationMetadataAsync(CancellationToken ct = default)
    {
        var cached = _cachedResult;
        if (cached != null)
        {
            return Task.FromResult(cached);
        }

        lock (CacheLock)
        {
            cached = _cachedResult;
            if (cached != null)
            {
                return Task.FromResult(cached);
            }

            var discovered = DiscoverNotifications(out var hadResolutionFailure);
            if (!hadResolutionFailure)
            {
                _cachedResult = discovered;
            }

            return Task.FromResult(discovered);
        }
    }

    private NotificationDiscoveryResultDto DiscoverNotifications(out bool hadResolutionFailure)
    {
        hadResolutionFailure = false;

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
            var domain = ExtractDomain(notificationType);
            var handlers = FindHandlersForNotification(
                notificationType,
                () => candidateHandlersByInterface ??= BuildCandidateHandlerMap(loadedAssemblies),
                out var notificationHadFailure);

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

        return new NotificationDiscoveryResultDto
        {
            Domains = groups.Values.OrderBy(g => g.Domain).ToList(),
            TotalNotifications = notificationTypes.Count,
            TotalHandlers = totalHandlers
        };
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
                    if (!iface.IsGenericType ||
                        iface.GetGenericTypeDefinition() != typeof(INotificationAsyncHandler<>))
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
        // Check if type inherits from MerchelloNotification (directly or indirectly)
        var baseType = type.BaseType;
        while (baseType != null)
        {
            if (baseType == typeof(MerchelloNotification))
                return true;

            // Check for generic base type MerchelloCancelableNotification<T>
            if (baseType.IsGenericType &&
                baseType.GetGenericTypeDefinition() == typeof(MerchelloCancelableNotification<>))
                return true;

            if (baseType == typeof(MerchelloSimpleCancelableNotification))
                return true;

            baseType = baseType.BaseType;
        }

        return false;
    }

    private static bool IsCancelableNotification(Type type)
    {
        return typeof(ICancelableNotification).IsAssignableFrom(type);
    }

    private List<NotificationHandlerInfoDto> FindHandlersForNotification(
        Type notificationType,
        Func<Dictionary<Type, List<Type>>> getCandidateHandlersByInterface,
        out bool hadResolutionFailure)
    {
        hadResolutionFailure = false;

        // Build the INotificationAsyncHandler<TNotification> type
        var handlerInterfaceType = typeof(INotificationAsyncHandler<>).MakeGenericType(notificationType);
        var handlerTypes = new List<Type>();

        // Tier 1: If IServiceCollection is available in DI, inspect descriptors directly
        // without failing all handlers when one handler cannot be constructed.
        var serviceCollection = serviceProvider.GetService<IServiceCollection>();
        if (serviceCollection != null)
        {
            using var scope = serviceProvider.CreateScope();
            foreach (var descriptor in serviceCollection.Where(d => d.ServiceType == handlerInterfaceType))
            {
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
                    try
                    {
                        var instance = descriptor.ImplementationFactory(scope.ServiceProvider);
                        if (instance != null)
                        {
                            try
                            {
                                handlerTypes.Add(instance.GetType());
                            }
                            finally
                            {
                                if (instance is IDisposable disposable)
                                {
                                    try
                                    {
                                        disposable.Dispose();
                                    }
                                    catch
                                    {
                                        // Ignore disposal errors from probe instance
                                    }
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

            return BuildHandlerDtos(handlerTypes);
        }

        // Tier 2: Resolve all registered handlers from DI in a short-lived scope.
        try
        {
            using var scope = serviceProvider.CreateScope();
            var handlers = scope.ServiceProvider.GetServices(handlerInterfaceType).ToList();
            foreach (var handler in handlers)
            {
                if (handler != null)
                {
                    handlerTypes.Add(handler.GetType());
                }
            }

            return BuildHandlerDtos(handlerTypes);
        }
        catch (Exception ex)
        {
            hadResolutionFailure = true;
            logger?.LogWarning(
                ex,
                "Failed to resolve all handlers for notification {NotificationType}. Falling back to per-handler resolution so valid handlers remain visible.",
                notificationType.FullName ?? notificationType.Name);
        }

        // Tier 3: Isolate handler resolution failures individually so one broken handler
        // does not hide all other valid handlers for this notification.
        var candidateMap = getCandidateHandlersByInterface();
        if (!candidateMap.TryGetValue(handlerInterfaceType, out var candidates))
        {
            return [];
        }

        using var fallbackScope = serviceProvider.CreateScope();
        foreach (var candidateType in candidates)
        {
            try
            {
                var resolved = fallbackScope.ServiceProvider.GetService(candidateType);
                if (resolved != null)
                {
                    handlerTypes.Add(resolved.GetType());
                    continue;
                }

                var created = ActivatorUtilities.CreateInstance(fallbackScope.ServiceProvider, candidateType);
                try
                {
                    handlerTypes.Add(created.GetType());
                }
                finally
                {
                    if (created is IDisposable disposable)
                    {
                        try
                        {
                            disposable.Dispose();
                        }
                        catch
                        {
                            // Ignore disposal errors from probe instance
                        }
                    }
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

        return BuildHandlerDtos(handlerTypes);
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
            < 500 => "Validation",
            < 1000 => "Early Processing",
            1000 => "Default",
            < 1500 => "Core Processing",
            < 2000 => "Business Rules",
            _ => "Late / External"
        };
    }
}
