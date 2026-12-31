using System.Reflection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.TestInfrastructure;

public class TestCollectionNameTests
{
    /// <summary>
    /// xUnit accepts a name that no definition has. Such a class then runs at the same time as others, although it was
    /// meant to run on its own.
    /// </summary>
    [Fact]
    public void EveryCollection_HasADefinition()
    {
        var types = typeof(TestCollectionNameTests).Assembly.GetTypes();
        var defined = types.SelectMany(t => NamesOf(t, typeof(CollectionDefinitionAttribute))).ToHashSet();

        defined.ShouldNotBeEmpty();
        types.SelectMany(t => NamesOf(t, typeof(CollectionAttribute)).Where(name => !defined.Contains(name)).Select(name => $"{t.Name}: {name}"))
            .ShouldBeEmpty();
    }

    private static IEnumerable<object?> NamesOf(Type type, Type attribute) =>
        type.CustomAttributes.Where(a => a.AttributeType == attribute).Select(a => a.ConstructorArguments[0].Value);
}
