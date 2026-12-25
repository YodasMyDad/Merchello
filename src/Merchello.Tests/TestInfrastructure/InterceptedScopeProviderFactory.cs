using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Builds a scope provider on the fixture's database whose DbContexts carry extra EF Core interceptors.
/// Use it to place a competing write (or a stale read) at an exact point between a service's read and its write
/// inside one scope, where running two calls together would only hit that point by luck.
/// </summary>
internal static class InterceptedScopeProviderFactory
{
    public static IEFCoreScopeProvider<MerchelloDbContext> Create(ServiceTestFixture fixture, params IInterceptor[] interceptors)
        => fixture.CreateScopeProvider(interceptors);
}
