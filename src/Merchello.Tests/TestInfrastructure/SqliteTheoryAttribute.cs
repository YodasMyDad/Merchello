using Xunit;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>A theory that only works on SQLite. It is skipped, with the reason, when the suite runs on SQL Server.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SqliteTheoryAttribute : TheoryAttribute
{
    public SqliteTheoryAttribute() => Skip = SqliteFactAttribute.SkipReason;
}
