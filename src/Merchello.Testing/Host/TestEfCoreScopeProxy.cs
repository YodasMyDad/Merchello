using System.Reflection;
using System.Runtime.ExceptionServices;
using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore.Storage;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Testing.Host;

/// <summary>
/// Dynamic <see cref="IEfCoreScope{MerchelloDbContext}"/> proxy backed by an isolated SQLite
/// <see cref="MerchelloDbContext"/>, supporting any generic <c>ExecuteWithContextAsync&lt;T&gt;</c> return type
/// with real transaction commit/rollback semantics matching Umbraco's <see cref="IEfCoreScope{T}"/>.
/// </summary>
public class TestEfCoreScopeProxy : DispatchProxy
{
    private MerchelloDbContext? _dbContext;
    private IDbContextTransaction? _transaction;
    private bool _completed;

    public static IEfCoreScope<MerchelloDbContext> Create(MerchelloDbContext dbContext)
    {
        var proxy = DispatchProxy.Create<IEfCoreScope<MerchelloDbContext>, TestEfCoreScopeProxy>();
        var instance = (TestEfCoreScopeProxy)(object)proxy;
        instance._dbContext = dbContext;
        instance._transaction = dbContext.Database.BeginTransaction();
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null)
        {
            return null;
        }

        if (targetMethod.Name == nameof(IEfCoreScope<MerchelloDbContext>.ExecuteWithContextAsync) &&
            args is { Length: > 0 } &&
            args[0] is Delegate callback)
        {
            try
            {
                return callback.DynamicInvoke(_dbContext);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        if (targetMethod.Name == nameof(IEfCoreScope<MerchelloDbContext>.Complete))
        {
            _completed = true;
            return true;
        }

        if (targetMethod.Name == nameof(IDisposable.Dispose))
        {
            try
            {
                if (_transaction is not null)
                {
                    if (_completed)
                    {
                        _transaction.Commit();
                    }
                    else
                    {
                        _transaction.Rollback();
                    }

                    _transaction.Dispose();
                    _transaction = null;
                }
            }
            finally
            {
                _dbContext?.Dispose();
                _dbContext = null;
            }

            return null;
        }

        return targetMethod.ReturnType.IsValueType
            ? Activator.CreateInstance(targetMethod.ReturnType)
            : null;
    }
}
