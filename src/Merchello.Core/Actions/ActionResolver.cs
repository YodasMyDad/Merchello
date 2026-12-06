using Merchello.Core.Actions.Interfaces;
using Merchello.Core.Actions.Models;
using Merchello.Core.Shared.Reflection;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Actions;

/// <summary>
/// Discovers and caches <see cref="IMerchelloAction"/> implementations via ExtensionManager
/// for the lifetime of the current DI scope.
/// </summary>
public class ActionResolver : IActionResolver, IDisposable
{
    private readonly ExtensionManager _extensionManager;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<ActionResolver> _logger;
    private readonly object _lock = new();
    private volatile IReadOnlyCollection<IMerchelloAction>? _cachedActions;
    private bool _disposed;

    public ActionResolver(
        ExtensionManager extensionManager,
        IServiceProvider serviceProvider,
        ILogger<ActionResolver> logger)
    {
        _extensionManager = extensionManager;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<IMerchelloAction> GetActions()
    {
        var cached = _cachedActions;
        if (cached != null)
        {
            return cached;
        }

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Double-check after acquiring lock
            if (_cachedActions != null)
            {
                return _cachedActions;
            }

            var actions = _extensionManager.GetInstances<IMerchelloAction>(
                    predicate: null,
                    useCaching: true,
                    serviceProvider: _serviceProvider)
                .Where(a => a != null)
                .Cast<IMerchelloAction>()
                .ToList();

            // Deduplicate by key and dispose discarded duplicate instances
            var uniqueActions = new List<IMerchelloAction>(actions.Count);
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var duplicateKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var action in actions)
            {
                if (seenKeys.Add(action.Metadata.Key))
                {
                    uniqueActions.Add(action);
                }
                else
                {
                    duplicateKeys.Add(action.Metadata.Key);
                    DisposeActionSafe(action);
                }
            }

            if (duplicateKeys.Count > 0)
            {
                _logger.LogWarning(
                    "Duplicate action keys detected: {DuplicateKeys}. Only the first instance of each will be used.",
                    string.Join(", ", duplicateKeys));
            }

            _cachedActions = uniqueActions;

            _logger.LogDebug(
                "Discovered {Count} backoffice actions: {Actions}",
                uniqueActions.Count,
                string.Join(", ", uniqueActions.Select(a => a.Metadata.Key)));

            return uniqueActions;
        }
    }

    /// <inheritdoc />
    public IReadOnlyCollection<IMerchelloAction> GetActionsForCategory(ActionCategory category)
    {
        return GetActions()
            .Where(a => a.Metadata.Category == category)
            .OrderBy(a => a.Metadata.SortOrder)
            .ToList();
    }

    /// <inheritdoc />
    public IMerchelloAction? GetAction(string key)
    {
        return GetActions()
            .FirstOrDefault(a => a.Metadata.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        IReadOnlyCollection<IMerchelloAction>? actionsToDispose;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            actionsToDispose = _cachedActions;
            _cachedActions = null;
        }

        if (actionsToDispose != null)
        {
            foreach (var action in actionsToDispose)
            {
                DisposeActionSafe(action);
            }
        }

        GC.SuppressFinalize(this);
    }

    private static void DisposeActionSafe(IMerchelloAction action)
    {
        if (action is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch
            {
                // Ignore disposal errors
            }
        }
    }
}
