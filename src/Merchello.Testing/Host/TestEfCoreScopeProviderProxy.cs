using System.Reflection;
using Merchello.Core.Data;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Testing.Host;

/// <summary>
/// Dynamic <see cref="IEFCoreScopeProvider{MerchelloDbContext}"/> proxy creating
/// <see cref="TestEfCoreScopeProxy"/> instances over an isolated test database.
/// </summary>
public class TestEfCoreScopeProviderProxy : DispatchProxy
{
    private Func<MerchelloDbContext>? _contextFactory;

    public static IEFCoreScopeProvider<MerchelloDbContext> Create(Func<MerchelloDbContext> contextFactory)
    {
        var proxy = DispatchProxy.Create<IEFCoreScopeProvider<MerchelloDbContext>, TestEfCoreScopeProviderProxy>();
        ((TestEfCoreScopeProviderProxy)(object)proxy)._contextFactory = contextFactory;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null)
        {
            return null;
        }

        if (targetMethod.Name == nameof(IEFCoreScopeProvider<MerchelloDbContext>.CreateScope) &&
            _contextFactory is not null)
        {
            return TestEfCoreScopeProxy.Create(_contextFactory());
        }

        return targetMethod.ReturnType.IsValueType
            ? Activator.CreateInstance(targetMethod.ReturnType)
            : null;
    }
}
