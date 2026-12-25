using Xunit;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Tests that run real queries on SQL Server. They share one migrated database, so they run one at a time.
/// Mark each test with <see cref="SqlServerFactAttribute"/> or <see cref="SqlServerTheoryAttribute"/>, and the class
/// with <c>[Trait("Category", SqlServerTestCollection.Category)]</c> so CI can select it.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class SqlServerTestCollection : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "SQL Server Tests";
    public const string Category = "SqlServer";
}
