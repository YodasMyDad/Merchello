using Merchello.Tests.TestInfrastructure.Databases;
using Xunit;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// A fact that needs SQL Server. It is reported as skipped, unless a server was asked for: then it fails without one
/// (see <see cref="SqlServerTestServer"/>).
/// </summary>
public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute() => Skip = SqlServerTestServer.SkipReason;
}
