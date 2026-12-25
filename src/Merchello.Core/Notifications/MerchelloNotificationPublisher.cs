using System.Collections.Concurrent;
using System.Reflection;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Shared.Locking;
using Merchello.Core.Webhooks.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;

namespace Merchello.Core.Notifications;

// NOTE: The Notifications folder uses a domain-based structure (Invoice/, Order/, Payment/, etc.)
// rather than the standard feature folder pattern. This is intentional for discoverability of
// notification types by domain area. See docs/internal/events-jobs-caching.md for details.

/// <summary>
/// Priority-aware notification publisher for Merchello.
/// Resolves both async (<see cref="INotificationAsyncHandler{TNotification}"/>) and sync
/// (<see cref="INotificationHandler{TNotification}"/>) handlers from DI and executes them in priority order.
/// </summary>
public class MerchelloNotificationPublisher(
    IServiceScopeFactory serviceScopeFactory,
    ILogger<MerchelloNotificationPublisher> logger) : IMerchelloNotificationPublisher, INotificationHandlerLookup
{
    private static readonly ConcurrentDictionary<Type, int> PriorityCache = new();

    public async Task PublishAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : INotification
    {
        ArgumentNullException.ThrowIfNull(notification);

        // A handler may need any lock, so it never runs while this request has a draft, shipment or invoice lock
        if (!HeldLock.TryHoldBack(() => HandleHeldBackAsync(notification)))
        {
            await HandleAllAsync(notification, cancellationToken);
        }
    }

    bool INotificationHandlerLookup.HasHandlers<TNotification>()
    {
        using var scope = serviceScopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<IServiceProviderIsService>() is not { } registrations ||
            registrations.IsService(typeof(INotificationAsyncHandler<TNotification>)) ||
            registrations.IsService(typeof(INotificationHandler<TNotification>));
    }

    private async Task HandleHeldBackAsync<TNotification>(TNotification notification)
        where TNotification : INotification
    {
        try
        {
            await HandleAllAsync(notification, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error publishing {NotificationType} after the release of a lock.", typeof(TNotification).Name);
        }
    }

    private async Task HandleAllAsync<TNotification>(TNotification notification, CancellationToken cancellationToken)
        where TNotification : INotification
    {
        RequestLock.StartFollowUp();

        // Create async scope that lives for the duration of handler execution
        await using var scope = serviceScopeFactory.CreateAsyncScope();
        var handlers = GetOrderedHandlers<TNotification>(scope.ServiceProvider);
        using var inlineDeliveries = InlineDeliveryQueue.OpenUnlessNested();

        // Post-commit notifications must run all handlers to completion even if the caller's
        // request token was cancelled after state was durably committed.
        foreach (var handler in handlers)
        {
            try
            {
                if (handler.AsyncHandler != null)
                {
                    await handler.AsyncHandler.HandleAsync(notification, CancellationToken.None);
                }
                else
                {
                    handler.SyncHandler!.Handle(notification);
                }
            }
            catch (Exception ex)
            {
                // Log error but continue to next handler - fail gracefully
                logger.LogError(ex, "Error executing notification handler {HandlerType} for {NotificationType}. Continuing with remaining handlers.",
                    handler.HandlerType.Name, typeof(TNotification).Name);
            }
        }

        if (inlineDeliveries != null)
        {
            // Emails and webhooks stored by the handlers go out now, within one time limit for the whole request.
            var budget = InlineDeliveryBudget.ForCurrentRequest(scope.ServiceProvider.GetService<IHttpContextAccessor>());
            await inlineDeliveries.CloseAndSendAsync(budget, cancellationToken);
        }
    }

    public async Task<bool> PublishCancelableAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : ICancelableNotification
    {
        ArgumentNullException.ThrowIfNull(notification);

        if (notification.Cancel)
        {
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Create async scope that lives for the duration of handler execution
        await using var scope = serviceScopeFactory.CreateAsyncScope();
        var handlers = GetOrderedHandlers<TNotification>(scope.ServiceProvider);

        foreach (var handler in handlers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (handler.AsyncHandler != null)
                {
                    await handler.AsyncHandler.HandleAsync(notification, cancellationToken);
                }
                else
                {
                    handler.SyncHandler!.Handle(notification);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (!notification.Cancel &&
                    notification is IFailClosedCancelableNotification { FailClosedOnHandlerError: true } failClosed)
                {
                    failClosed.CancelOnHandlerError("Operation cancelled because a security validation handler failed.");
                    logger.LogError(
                        ex,
                        "Security-critical cancelable notification handler {HandlerType} failed for {NotificationType}; failing closed.",
                        handler.HandlerType.Name,
                        typeof(TNotification).Name);
                    return true;
                }

                // Log error but continue to next handler unless the handler already cancelled the notification
                logger.LogError(ex, "Error executing notification handler {HandlerType} for {NotificationType}. Continuing with remaining handlers.",
                    handler.HandlerType.Name, typeof(TNotification).Name);
            }

            if (notification.Cancel)
            {
                logger.LogInformation(
                    "Notification {NotificationType} cancelled by handler {HandlerType}",
                    typeof(TNotification).Name, handler.HandlerType.Name);
                return true;
            }
        }

        return notification.Cancel;
    }

    private List<ResolvedHandler<TNotification>> GetOrderedHandlers<TNotification>(IServiceProvider scopedProvider)
        where TNotification : INotification
    {
        var asyncHandlers = scopedProvider.GetServices<INotificationAsyncHandler<TNotification>>();
        var syncHandlers = scopedProvider.GetServices<INotificationHandler<TNotification>>();

        var resolved = new List<ResolvedHandler<TNotification>>();
        foreach (var handler in asyncHandlers)
        {
            var handlerType = handler.GetType();
            resolved.Add(new ResolvedHandler<TNotification>(handlerType, GetHandlerPriority(handlerType), handler, null));
        }

        foreach (var handler in syncHandlers)
        {
            var handlerType = handler.GetType();
            resolved.Add(new ResolvedHandler<TNotification>(handlerType, GetHandlerPriority(handlerType), null, handler));
        }

        if (resolved.Count <= 1)
        {
            return resolved;
        }

        // Stable sort by priority (lower values execute first; ties preserve registration order)
        return resolved
            .OrderBy(h => h.Priority)
            .ToList();
    }

    private static int GetHandlerPriority(Type handlerType)
    {
        return PriorityCache.GetOrAdd(handlerType, type =>
        {
            var attribute = type.GetCustomAttribute<NotificationHandlerPriorityAttribute>();
            return attribute?.Priority ?? NotificationHandlerPriorityAttribute.DefaultPriority;
        });
    }

    private readonly record struct ResolvedHandler<TNotification>(
        Type HandlerType,
        int Priority,
        INotificationAsyncHandler<TNotification>? AsyncHandler,
        INotificationHandler<TNotification>? SyncHandler)
        where TNotification : INotification;
}
