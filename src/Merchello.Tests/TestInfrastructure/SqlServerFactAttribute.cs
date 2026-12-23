using Merchello.Tests.TestInfrastructure.Databases;
using Xunit;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// A fact that needs SQL Server. It is reported as skipped when no server is available, and fails instead when one
/// was asked for (see <see cref="SqlServerTestServer.IsRequired"/>).
/// </summary>
public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute() => Skip = SqlServerTestServer.SkipReason;
}
