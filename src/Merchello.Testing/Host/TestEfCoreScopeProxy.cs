using System.Reflection;
using System.Runtime.ExceptionServices;
using Merchello.Core.Data;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Testing.Host;

/// <summary>
/// Dynamic <see cref="IEfCoreScope{MerchelloDbContext}"/> proxy backed by an isolated SQLite
/// <see cref="MerchelloDbContext"/>, supporting both <c>ExecuteWithContextAsync</c> overloads
/// (<c>Func&lt;TDbContext, Task&lt;T&gt;&gt;</c> and <c>Func&lt;TDbContext, Task&gt;</c>) for any generic argument,
/// with ambient scope nesting, Umbraco's innermost-first disposal rule, and real transaction commit/rollback
/// semantics matching Umbraco's <see cref="IEfCoreScope{T}"/>.
/// </summary>
public class TestEfCoreScopeProxy : DispatchProxy
{
    private AmbientTestEfCoreScopeState? _state;
    private AsyncLocal<AmbientTestEfCoreScopeState?>? _ambientSlot;
    private bool _isRoot;
    private bool _explicitlyCompleted;
    private bool _disposed;

    public static IEfCoreScope<MerchelloDbContext> Create(MerchelloDbContext dbContext)
    {
        var transaction = dbContext.Database.BeginTransaction();
        var state = new AmbientTestEfCoreScopeState(dbContext, transaction);
        return CreateRoot(state, ambientSlot: null);
    }

    internal static IEfCoreScope<MerchelloDbContext> CreateRoot(
        AmbientTestEfCoreScopeState state,
        AsyncLocal<AmbientTestEfCoreScopeState?>? ambientSlot)
    {
        var proxy = DispatchProxy.Create<IEfCoreScope<MerchelloDbContext>, TestEfCoreScopeProxy>();
        var instance = (TestEfCoreScopeProxy)(object)proxy;
        instance._state = state;
        instance._ambientSlot = ambientSlot;
        instance._isRoot = true;
        state.Push(instance);
        return proxy;
    }

    internal static IEfCoreScope<MerchelloDbContext> CreateNested(AmbientTestEfCoreScopeState state)
    {
        var proxy = DispatchProxy.Create<IEfCoreScope<MerchelloDbContext>, TestEfCoreScopeProxy>();
        var instance = (TestEfCoreScopeProxy)(object)proxy;
        instance._state = state;
        instance._isRoot = false;
        state.Push(instance);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null)
        {
            return null;
        }

        // Both interface overloads share this name and take the callback as their only argument:
        // Task<T> ExecuteWithContextAsync<T>(Func<TDbContext, Task<T>>) and
        // Task ExecuteWithContextAsync<T>(Func<TDbContext, Task>). The callback's own task already has the
        // overload's return type, so returning it makes the caller await the callback itself.
        if (targetMethod.Name == nameof(IEfCoreScope<MerchelloDbContext>.ExecuteWithContextAsync) &&
            args is { Length: > 0 } &&
            args[0] is Delegate callback)
        {
            if (_disposed || _explicitlyCompleted)
            {
                throw new InvalidOperationException(
                    "Cannot call ExecuteWithContextAsync on an EFCoreScope after Complete() or Dispose().");
            }

            try
            {
                return callback.DynamicInvoke(_state?.DbContext);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        if (targetMethod.Name == nameof(IEfCoreScope<MerchelloDbContext>.Complete))
        {
            if (!_disposed)
            {
                _explicitlyCompleted = true;
            }

            return !_disposed && (_state is null || !_state.Aborted);
        }

        if (targetMethod.Name == nameof(IDisposable.Dispose))
        {
            if (_disposed)
            {
                return null;
            }

            _disposed = true;
            var state = _state;
            _state = null;

            if (state is null)
            {
                return null;
            }

            // Umbraco only lets the ambient (innermost) scope be disposed. Anything else means a child scope was
            // left open or two flows interleaved on one ambient scope (Task.WhenAll over DB-touching calls), so
            // the shared transaction is poisoned and the failure is surfaced once this scope has been released.
            var isAmbient = state.Pop(this);
            if (!_explicitlyCompleted || !isAmbient)
            {
                state.Aborted = true;
            }

            if (_isRoot)
            {
                CloseRoot(state);
            }

            if (!isAmbient)
            {
                throw new InvalidOperationException(
                    "The Scope being disposed is not the Ambient Scope. This typically indicates that a child " +
                    "Scope was not disposed, or flowed to a child thread that was not awaited, or concurrent " +
                    "threads are accessing the same Scope (Ambient context) which is not supported " +
                    "(for example Task.WhenAll over database calls).");
            }

            return null;
        }

        return targetMethod.ReturnType.IsValueType
            ? Activator.CreateInstance(targetMethod.ReturnType)
            : null;
    }

    private void CloseRoot(AmbientTestEfCoreScopeState state)
    {
        state.IsClosed = true;

        try
        {
            if (_ambientSlot is not null && ReferenceEquals(_ambientSlot.Value, state))
            {
                _ambientSlot.Value = null;
            }

            try
            {
                if (state.Aborted)
                {
                    state.Transaction.Rollback();
                }
                else
                {
                    state.Transaction.Commit();
                }
            }
            finally
            {
                state.Transaction.Dispose();
            }
        }
        finally
        {
            state.DbContext.Dispose();
        }
    }
}
