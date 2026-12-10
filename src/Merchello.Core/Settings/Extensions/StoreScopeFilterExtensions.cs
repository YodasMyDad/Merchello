using System.Linq.Expressions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;

namespace Merchello.Core.Settings.Extensions;

/// <summary>
/// EF Core LINQ query extensions for enforcing <see cref="StoreScopeFilter"/> consistently
/// (including single-store, default-store legacy <c>StoreId == null</c>, unrestricted all-stores,
/// and non-admin restricted subset <c>AllowedStoreIds</c>) across both SQLite and SQL Server.
/// </summary>
public static class StoreScopeFilterExtensions
{
    public static IQueryable<T> ApplyStoreScope<T>(
        this IQueryable<T> query,
        IStoreContext? storeContext,
        Expression<Func<T, Guid?>> storeIdSelector)
    {
        if (storeContext == null)
        {
            return query;
        }

        return query.ApplyStoreScope(storeContext.GetScopeFilter(), storeIdSelector);
    }

    public static IQueryable<T> ApplyStoreScope<T>(
        this IQueryable<T> query,
        StoreScopeFilter? filter,
        Expression<Func<T, Guid?>> storeIdSelector)
    {
        if (!filter.HasValue)
        {
            return query;
        }

        return query.ApplyStoreScope(filter.Value, storeIdSelector);
    }

    public static IQueryable<T> ApplyStoreScope<T>(
        this IQueryable<T> query,
        StoreScopeFilter filter,
        Expression<Func<T, Guid?>> storeIdSelector)
    {
        if (filter.IsUnrestrictedAllStores)
        {
            return query;
        }

        var param = storeIdSelector.Parameters[0];
        var member = storeIdSelector.Body;
        var nullConst = Expression.Constant(null, typeof(Guid?));
        var isNullExpr = Expression.Equal(member, nullConst);

        Expression predicateBody;

        if (filter.IsAllStores && filter.AllowedStoreIds != null)
        {
            var allowed = filter.AllowedStoreIds.ToList();
            if (allowed.Count == 0 && !filter.AllowedIncludesDefault)
            {
                return query.Where(_ => false);
            }

            if (allowed.Count == 0)
            {
                predicateBody = isNullExpr;
            }
            else
            {
                var containsMethod = typeof(List<Guid>).GetMethod(nameof(List<Guid>.Contains), [typeof(Guid)])!;
                var hasValueExpr = Expression.Property(member, nameof(Nullable<Guid>.HasValue));
                var valueExpr = Expression.Property(member, nameof(Nullable<Guid>.Value));
                var inListExpr = Expression.AndAlso(
                    hasValueExpr,
                    Expression.Call(Expression.Constant(allowed), containsMethod, valueExpr));

                predicateBody = filter.AllowedIncludesDefault
                    ? Expression.OrElse(isNullExpr, inListExpr)
                    : inListExpr;
            }
        }
        else if (filter.IsDefaultStore)
        {
            var storeIdConst = Expression.Constant((Guid?)filter.StoreId, typeof(Guid?));
            predicateBody = Expression.OrElse(isNullExpr, Expression.Equal(member, storeIdConst));
        }
        else
        {
            var storeIdConst = Expression.Constant((Guid?)filter.StoreId, typeof(Guid?));
            predicateBody = Expression.Equal(member, storeIdConst);
        }

        var lambda = Expression.Lambda<Func<T, bool>>(predicateBody, param);
        return query.Where(lambda);
    }

    public static bool MatchesStoreScope(this Guid? entityStoreId, IStoreContext? storeContext)
    {
        if (storeContext == null)
        {
            return true;
        }

        return entityStoreId.MatchesStoreScope(storeContext.GetScopeFilter());
    }

    public static bool MatchesStoreScope(this Guid? entityStoreId, StoreScopeFilter? filter)
    {
        if (!filter.HasValue)
        {
            return true;
        }

        return entityStoreId.MatchesStoreScope(filter.Value);
    }

    public static bool MatchesStoreScope(this Guid? entityStoreId, StoreScopeFilter filter)
    {
        if (filter.IsUnrestrictedAllStores)
        {
            return true;
        }

        if (filter.IsAllStores && filter.AllowedStoreIds != null)
        {
            return (filter.AllowedIncludesDefault && !entityStoreId.HasValue) ||
                   (entityStoreId.HasValue && filter.AllowedStoreIds.Contains(entityStoreId.Value));
        }

        if (filter.IsDefaultStore)
        {
            return !entityStoreId.HasValue || entityStoreId.Value == filter.StoreId;
        }

        return entityStoreId.HasValue && entityStoreId.Value == filter.StoreId;
    }

    /// <summary>
    /// Resolves the target store metadata needed to enter a store scope synchronously in the caller.
    /// IMPORTANT: Never call <see cref="IStoreContext.BeginScope(Guid, string?, bool)"/> inside an
    /// <c>async</c> helper method — .NET <see cref="AsyncLocal{T}"/> mutations made inside an
    /// <c>async</c> method do not flow back out to the caller when the task completes.
    /// Await this method and then call <see cref="BeginResolvedStoreScope"/> synchronously.
    /// </summary>
    public static async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveStoreScopeTargetAsync(
        this IStoreContext? storeContext,
        Guid? entityStoreId,
        IMerchelloMultiStoreService? multiStoreService,
        CancellationToken cancellationToken = default)
    {
        if (storeContext == null)
        {
            return null;
        }

        if (entityStoreId.HasValue && entityStoreId.Value != Guid.Empty)
        {
            if (storeContext.CurrentStoreId == entityStoreId.Value && !storeContext.IsAllStoresScope)
            {
                return null;
            }

            if (multiStoreService != null)
            {
                var store = await multiStoreService.GetStoreByIdAsync(entityStoreId.Value, cancellationToken);
                if (store != null)
                {
                    return (store.Id, store.StoreKey, store.IsDefault);
                }
            }

            return (entityStoreId.Value, null, false);
        }

        if (multiStoreService != null)
        {
            var defaultStore = await multiStoreService.GetDefaultStoreAsync(cancellationToken);
            if (defaultStore != null)
            {
                if (storeContext.CurrentStoreId == defaultStore.Id && !storeContext.IsAllStoresScope && storeContext.IsDefaultStore)
                {
                    return null;
                }

                return (defaultStore.Id, defaultStore.StoreKey, defaultStore.IsDefault);
            }
        }

        if (storeContext.IsAllStoresScope || !storeContext.IsDefaultStore)
        {
            return (Guid.Empty, StoreContext.DefaultStoreKey, true);
        }

        return null;
    }

    /// <summary>
    /// Synchronously enters the store scope previously resolved by <see cref="ResolveStoreScopeTargetAsync"/>.
    /// </summary>
    public static IDisposable? BeginResolvedStoreScope(
        this IStoreContext? storeContext,
        (Guid StoreId, string? StoreKey, bool IsDefault)? target)
    {
        if (storeContext == null || !target.HasValue)
        {
            return null;
        }

        return storeContext.BeginScope(target.Value.StoreId, target.Value.StoreKey, target.Value.IsDefault);
    }
}
