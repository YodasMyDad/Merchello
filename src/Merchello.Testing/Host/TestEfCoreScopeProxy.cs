using System.Reflection;
using Merchello.Core.Data;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Testing.Host;

/// <summary>
/// Dynamic <see cref="IEfCoreScope{MerchelloDbContext}"/> proxy backed by an isolated SQLite
/// <see cref="MerchelloDbContext"/>, supporting any generic <c>ExecuteWithContextAsync&lt;T&gt;</c> return type.
/// </summary>
public class TestEfCoreScopeProxy : DispatchProxy
{
    private MerchelloDbContext? _dbContext;

    public static IEfCoreScope<MerchelloDbContext> Create(MerchelloDbContext dbContext)
    {
        var proxy = DispatchProxy.Create<IEfCoreScope<MerchelloDbContext>, TestEfCoreScopeProxy>();
        ((TestEfCoreScopeProxy)(object)proxy)._dbContext = dbContext;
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
            return callback.DynamicInvoke(_dbContext);
        }

        if (targetMethod.Name == nameof(IEfCoreScope<MerchelloDbContext>.Complete))
        {
            return true;
        }

        if (targetMethod.Name == nameof(IDisposable.Dispose))
        {
            _dbContext?.Dispose();
            return null;
        }

        return targetMethod.ReturnType.IsValueType
            ? Activator.CreateInstance(targetMethod.ReturnType)
            : null;
    }
}
