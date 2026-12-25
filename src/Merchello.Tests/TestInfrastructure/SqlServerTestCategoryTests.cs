using System.Reflection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.TestInfrastructure;

public class SqlServerTestCategoryTests
{
    /// <summary>
    /// The CI job without a SQL Server leaves out this category. A test that needs a server and does not have the category
    /// fails there.
    /// </summary>
    [Fact]
    public void EveryTestThatNeedsSqlServer_HasTheCategory()
    {
        var tests = typeof(SqlServerTestCategoryTests).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods())
            .Where(m => m.CustomAttributes.Any(a => a.AttributeType == typeof(SqlServerFactAttribute) || a.AttributeType == typeof(SqlServerTheoryAttribute)))
            .ToList();

        tests.ShouldNotBeEmpty();
        tests.Where(m => !HasCategory(m) && !HasCategory(m.DeclaringType!)).Select(m => $"{m.DeclaringType!.Name}.{m.Name}").ShouldBeEmpty();
    }

    private static bool HasCategory(MemberInfo member) => member.CustomAttributes.Any(a =>
        a.AttributeType == typeof(TraitAttribute) &&
        a.ConstructorArguments[0].Value is "Category" &&
        a.ConstructorArguments[1].Value is SqlServerTestCollection.Category);
}
