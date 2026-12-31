using Merchello.Tests.TestInfrastructure.Databases;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Collection fixture for <see cref="SqlServerTestCollection"/>. xUnit creates collection fixtures even when every
/// test in the collection is skipped, so the database is created on first use. When that fails, the next test tries again.
/// </summary>
public sealed class SqlServerFixture : IDisposable
{
    private SqlServerServiceTestFixture? _services;

    /// <summary>The Merchello services running on SQL Server.</summary>
    public ServiceTestFixture Services => _services ??= new SqlServerServiceTestFixture();

    /// <summary>Returns <see cref="Services"/> with an empty database and default mocks.</summary>
    public ServiceTestFixture ResetServices()
    {
        Services.ResetDatabase();
        Services.ResetMocks();
        return Services;
    }

    public void Dispose() => _services?.Dispose();
}
