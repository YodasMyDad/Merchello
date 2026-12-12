using System.Reflection;
using Merchello.Core.Data;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Testing.Host;

/// <summary>
/// Dynamic <see cref="IEFCoreScopeProvider{MerchelloDbContext}"/> proxy creating
/// <see cref="TestEfCoreScopeProxy"/> instances over an isolated test database with
/// <see cref="AsyncLocal{T}"/>-backed ambient scope nesting matching Umbraco's <c>EFCoreScopeProvider</c>.
/// </summary>
public class TestEfCoreScopeProviderProxy : DispatchProxy
{
    private readonly AsyncLocal<AmbientTestEfCoreScopeState?> _ambientScope = new();
    private Func<MerchelloDbContext>? _contextFactory;

    public static IEFCoreScopeProvider<MerchelloDbContext> Create(Func<MerchelloDbContext> contextFactory)
    {
        var proxy = DispatchProxy.Create<IEFCoreScopeProvider<MerchelloDbContext>, TestEfCoreScopeProviderProxy>();
        ((TestEfCoreScopeProviderProxy)(object)proxy)._contextFactory = contextFactory;
        return proxy;
    }

    /// <summary>
    /// Returns <c>true</c> when the calling async flow is inside a scope created by <paramref name="provider"/>
    /// that has not been disposed yet. A scope opened while this returns <c>true</c> nests into that scope's
    /// DbContext and transaction, so assert <c>false</c> from a mocked collaborator callback to prove the code
    /// under test released its scope before calling out (notifications, HTTP, other services).
    /// </summary>
    /// <param name="provider">A provider returned by <see cref="Create"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="provider"/> was not created by <see cref="Create"/>.</exception>
    public static bool HasAmbientScope(IEFCoreScopeProvider<MerchelloDbContext> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        if ((object)provider is not TestEfCoreScopeProviderProxy proxy)
        {
            throw new ArgumentException(
                $"The scope provider was not created by {nameof(TestEfCoreScopeProviderProxy)}.{nameof(Create)}.",
                nameof(provider));
        }

        return proxy._ambientScope.Value is { IsClosed: false };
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
            // CreateScope(RepositoryCacheMode repositoryCacheMode, bool? scopeFileSystems): neither argument
            // affects completion. Umbraco's EF Core scopes never auto-complete, so every scope must call Complete().
            var existingAmbient = _ambientScope.Value;
            if (existingAmbient is { IsClosed: false })
            {
                return TestEfCoreScopeProxy.CreateNested(existingAmbient);
            }

            var dbContext = _contextFactory();
            var transaction = dbContext.Database.BeginTransaction();
            var rootState = new AmbientTestEfCoreScopeState(dbContext, transaction);
            _ambientScope.Value = rootState;
            return TestEfCoreScopeProxy.CreateRoot(rootState, _ambientScope);
        }

        return targetMethod.ReturnType.IsValueType
            ? Activator.CreateInstance(targetMethod.ReturnType)
            : null;
    }
}
