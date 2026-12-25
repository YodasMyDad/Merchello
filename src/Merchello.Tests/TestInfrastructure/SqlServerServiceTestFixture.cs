using Merchello.Tests.TestInfrastructure.Databases;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// <see cref="ServiceTestFixture"/> on a throwaway SQL Server database built by the real SQL Server migrations.
/// Get it from <see cref="SqlServerFixture"/>, which only creates it when a SQL Server test really runs.
/// </summary>
public sealed class SqlServerServiceTestFixture() : ServiceTestFixture(new SqlServerTestDatabase());
