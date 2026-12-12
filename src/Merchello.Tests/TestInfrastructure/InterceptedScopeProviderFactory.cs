using Merchello.Core.Data;
using Merchello.Testing.Host;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Builds a <see cref="TestEfCoreScopeProviderProxy"/> over the fixture's SQLite database whose DbContexts carry
/// extra EF Core interceptors. The harness opens every scope's transaction eagerly, so two "concurrent" calls are
/// always serialised on SQLite; an interceptor is the only way to place a competing write (or a stale read) at an
/// exact point between a service's read and its write inside one scope.
/// </summary>
internal static class InterceptedScopeProviderFactory
{
    public static IEFCoreScopeProvider<MerchelloDbContext> Create(ServiceTestFixture fixture, params IInterceptor[] interceptors)
    {
        var connectionString = fixture.DbContext.Database.GetConnectionString()
            ?? throw new InvalidOperationException("The fixture DbContext has no connection string.");

        return TestEfCoreScopeProviderProxy.Create(() => new MerchelloDbContext(
            new DbContextOptionsBuilder<MerchelloDbContext>()
                .UseSqlite(connectionString)
                .AddInterceptors([new MaxLengthEnforcingSaveChangesInterceptor(), .. interceptors])
                .Options));
    }
}
