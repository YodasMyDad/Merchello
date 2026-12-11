using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Merchello.Core.Data;

/// <summary>
/// Wraps Umbraco's pooled <see cref="IDbContextFactory{TContext}"/> for <see cref="MerchelloDbContext"/>
/// so first-boot interactive installs (which start in <c>RuntimeLevel.Install</c> before a connection string
/// exists in <c>appsettings.json</c>) cannot permanently poison <c>DbContextPool&lt;MerchelloDbContext&gt;</c>
/// with an unconfigured context instance. Once Umbraco writes the connection string and transitions to
/// <c>RuntimeLevel.Run</c>, a cleanly configured <see cref="PooledDbContextFactory{TContext}"/> is lazily
/// created and reused for the lifetime of the host.
/// </summary>
public sealed class ResilientMerchelloDbContextFactory : IDbContextFactory<MerchelloDbContext>
{
    private readonly IDbContextFactory<MerchelloDbContext> _innerFactory;
    private readonly DbContextOptions<MerchelloDbContext> _initialOptions;
    private readonly IServiceProvider _serviceProvider;
    private readonly bool _hasInitialProvider;
    private readonly Lock _initializationLock = new();
    private volatile IDbContextFactory<MerchelloDbContext>? _deferredFactory;

    public ResilientMerchelloDbContextFactory(
        IDbContextFactory<MerchelloDbContext> innerFactory,
        DbContextOptions<MerchelloDbContext> initialOptions,
        IServiceProvider serviceProvider)
    {
        _innerFactory = innerFactory;
        _initialOptions = initialOptions;
        _serviceProvider = serviceProvider;
        _hasInitialProvider = initialOptions.Extensions.Any(extension => extension.Info.IsDatabaseProvider);
    }

    public MerchelloDbContext CreateDbContext()
    {
        if (_hasInitialProvider)
        {
            return _innerFactory.CreateDbContext();
        }

        var deferred = _deferredFactory;
        if (deferred is not null)
        {
            return deferred.CreateDbContext();
        }

        lock (_initializationLock)
        {
            if (_deferredFactory is not null)
            {
                return _deferredFactory.CreateDbContext();
            }

            var configuredOptions = MerchelloDbContext.ConfigureOptions(_initialOptions, _serviceProvider);
            if (configuredOptions.Extensions.Any(extension => extension.Info.IsDatabaseProvider))
            {
                var pooledFactory = new PooledDbContextFactory<MerchelloDbContext>(configuredOptions);
                _deferredFactory = pooledFactory;
                return pooledFactory.CreateDbContext();
            }
        }

        // Still before database configuration (RuntimeLevel.Install): return a non-pooled context
        // instead of touching _innerFactory so its pool never caches an unconfigured instance.
        return new MerchelloDbContext(_initialOptions);
    }
}
