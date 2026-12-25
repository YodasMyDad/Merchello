using Merchello.Tests.TestInfrastructure.Databases;
using Xunit;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// The theory version of <see cref="SqlServerFactAttribute"/>.
/// </summary>
public sealed class SqlServerTheoryAttribute : TheoryAttribute
{
    public SqlServerTheoryAttribute() => Skip = SqlServerTestServer.SkipReason;
}
