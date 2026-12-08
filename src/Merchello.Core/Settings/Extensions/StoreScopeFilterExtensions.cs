using System.Linq.Expressions;
using Merchello.Core.Settings.Models;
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
}
