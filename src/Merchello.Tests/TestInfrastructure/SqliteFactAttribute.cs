using Xunit;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>A test that only works on SQLite. It is skipped, with the reason, when the suite runs on SQL Server.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SqliteFactAttribute : FactAttribute
{
    public SqliteFactAttribute() => Skip = SkipReason;

    internal static string? SkipReason => ServiceTestFixture.UsesSqlServer ? "Only on SQLite, for example because it uses a trigger of SQLite." : null;
}
