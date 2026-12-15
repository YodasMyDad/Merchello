using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Http;

namespace Merchello.Core.Settings.Services;

/// <summary>
/// Ambient multi-store context backed by an <see cref="AsyncLocal{T}"/> stack with HTTP-request fallback
/// so explicit <see cref="BeginScope"/> calls flow safely across nested <c>IServiceScopeFactory</c> scopes
/// (e.g. background jobs, Umbraco.AI tools, and Umbraco Automate actions).
/// </summary>
public sealed class StoreContext(IHttpContextAccessor? httpContextAccessor = null) : IStoreContext
{
    public const string HttpContextItemKey = "Merchello.ActiveStoreContext";
    public const string DefaultStoreKey = "default";

    private sealed record StoreContextState(
        Guid StoreId,
        string StoreKey,
        bool IsDefaultStore,
        bool IsMultiStoreActive,
        bool IsAllStoresScope,
        IReadOnlySet<Guid>? AllowedStoreIds = null,
        bool AllowedIncludesDefault = false);

    private static readonly AsyncLocal<StoreContextState?> AmbientScope = new();

    private StoreContextState? _requestState;

    private StoreContextState CurrentState
    {
        get
        {
            if (AmbientScope.Value is { } ambient)
            {
                return ambient;
            }

            if (_requestState is { } local)
            {
                return local;
            }

            if (httpContextAccessor?.HttpContext?.Items.TryGetValue(HttpContextItemKey, out var item) == true &&
                item is StoreContextState httpState)
            {
                return httpState;
            }

            return new StoreContextState(
                StoreId: Guid.Empty,
                StoreKey: DefaultStoreKey,
                IsDefaultStore: true,
                IsMultiStoreActive: false,
                IsAllStoresScope: false);
        }
    }

    public Guid CurrentStoreId => CurrentState.StoreId;

    public string CurrentStoreKey => CurrentState.StoreKey;

    public bool IsDefaultStore => CurrentState.IsDefaultStore;

    public bool IsMultiStoreActive => CurrentState.IsMultiStoreActive;

    public bool IsAllStoresScope => CurrentState.IsAllStoresScope;

    public void SetStore(
        Guid storeId,
        string storeKey,
        bool isDefaultStore = true,
        bool isMultiStoreActive = false,
        bool isAllStoresScope = false)
    {
        var normalizedKey = string.IsNullOrWhiteSpace(storeKey)
            ? DefaultStoreKey
            : storeKey.Trim().ToLowerInvariant();

        var state = new StoreContextState(
            storeId,
            normalizedKey,
            isDefaultStore,
            isMultiStoreActive,
            isAllStoresScope);

        _requestState = state;

        if (httpContextAccessor?.HttpContext is { } httpContext)
        {
            httpContext.Items[HttpContextItemKey] = state;
        }
    }

    public void SetAllowedStores(IReadOnlyCollection<Guid>? allowedStoreIds, bool includesDefaultStore = false)
    {
        var current = CurrentState;
        var nextState = current with
        {
            AllowedStoreIds = allowedStoreIds != null ? allowedStoreIds.ToHashSet() : null,
            AllowedIncludesDefault = includesDefaultStore
        };

        if (AmbientScope.Value != null)
        {
            AmbientScope.Value = nextState;
        }

        _requestState = nextState;
        if (httpContextAccessor?.HttpContext is { } httpContext)
        {
            httpContext.Items[HttpContextItemKey] = nextState;
        }
    }

    public IDisposable BeginScope(Guid storeId, string? storeKey = null, bool isDefaultStore = false)
        => BeginScope(
            storeId,
            storeKey,
            isDefaultStore,
            isMultiStoreActive: CurrentState.IsMultiStoreActive || (!isDefaultStore && storeId != Guid.Empty));

    public IDisposable BeginScope(Guid storeId, string? storeKey, bool isDefaultStore, bool isMultiStoreActive)
    {
        var previousAmbient = AmbientScope.Value;
        var previousRequest = _requestState;
        var current = CurrentState;
        var normalizedKey = !string.IsNullOrWhiteSpace(storeKey)
            ? storeKey.Trim().ToLowerInvariant()
            : (storeId == Guid.Empty || isDefaultStore
                ? DefaultStoreKey
                : (storeId == current.StoreId ? current.StoreKey : storeId.ToString("N")));

        var nextState = new StoreContextState(
            storeId,
            normalizedKey,
            isDefaultStore,
            IsMultiStoreActive: isMultiStoreActive || current.IsMultiStoreActive || (!isDefaultStore && storeId != Guid.Empty),
            IsAllStoresScope: false,
            AllowedStoreIds: null,
            AllowedIncludesDefault: false);

        AmbientScope.Value = nextState;
        _requestState = nextState;

        return new ScopeRestorer(this, previousAmbient, previousRequest);
    }

    public IDisposable BeginAllStoresScope()
    {
        var previousAmbient = AmbientScope.Value;
        var previousRequest = _requestState;
        var current = CurrentState;
        var nextState = current with { IsAllStoresScope = true };
        AmbientScope.Value = nextState;
        _requestState = nextState;
        return new ScopeRestorer(this, previousAmbient, previousRequest);
    }

    public static StoreScopeFilter? TryGetAmbientScopeFilter(IHttpContextAccessor? httpContextAccessor = null)
    {
        StoreContextState? state = AmbientScope.Value;
        if (state == null &&
            httpContextAccessor?.HttpContext?.Items.TryGetValue(HttpContextItemKey, out var item) == true &&
            item is StoreContextState httpState)
        {
            state = httpState;
        }

        if (state == null)
        {
            return null;
        }

        return new StoreScopeFilter(
            state.IsAllStoresScope,
            state.IsDefaultStore || state.StoreId == Guid.Empty,
            state.StoreId)
        {
            AllowedStoreIds = state.AllowedStoreIds,
            AllowedIncludesDefault = state.AllowedIncludesDefault
        };
    }

    public StoreScopeFilter GetScopeFilter()
    {
        var state = CurrentState;
        return new StoreScopeFilter(
            state.IsAllStoresScope,
            state.IsDefaultStore || state.StoreId == Guid.Empty,
            state.StoreId)
        {
            AllowedStoreIds = state.AllowedStoreIds,
            AllowedIncludesDefault = state.AllowedIncludesDefault
        };
    }

    public Guid? GetStampStoreId()
    {
        var id = CurrentState.StoreId;
        return id == Guid.Empty ? null : id;
    }

    private sealed class ScopeRestorer(
        StoreContext owner,
        StoreContextState? previousAmbient,
        StoreContextState? previousRequest) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            AmbientScope.Value = previousAmbient;
            owner._requestState = previousRequest;
        }
    }
}
