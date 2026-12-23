using Merchello.Tests.TestInfrastructure.Databases;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Collection fixture for <see cref="SqlServerTestCollection"/>. xUnit creates collection fixtures even when every
/// test in the collection is skipped, so the database is created on first use.
/// </summary>
public sealed class SqlServerFixture : IDisposable
{
    private readonly Lazy<SqlServerServiceTestFixture> _services = new(() => new SqlServerServiceTestFixture());

    /// <summary>The Merchello services running on SQL Server.</summary>
    public ServiceTestFixture Services => _services.Value;

    /// <summary>Returns <see cref="Services"/> with an empty database and default mocks.</summary>
    public ServiceTestFixture ResetServices()
    {
        Services.ResetDatabase();
        Services.ResetMocks();
        return Services;
    }

    public void Dispose()
    {
        if (_services.IsValueCreated)
        {
            _services.Value.Dispose();
        }
    }
}
