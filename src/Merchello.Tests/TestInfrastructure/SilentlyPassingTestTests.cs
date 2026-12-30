using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using Xunit;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>Keeps two patterns out of the tests that make a test pass although it checked nothing.</summary>
public class SilentlyPassingTestTests
{
    /// <summary>
    /// <c>x?.Name.ShouldBe("a")</c> checks nothing when x is null, because <c>?.</c> skips the rest of the expression.
    /// Write <c>x.ShouldNotBeNull().Name.ShouldBe("a")</c>, or <c>(x?.Name).ShouldBe(...)</c> when null is a valid answer.
    /// </summary>
    [Fact]
    public void NoAssertionIsSkippedByANullConditional() =>
        Find(root => root.DescendantNodes().OfType<ConditionalAccessExpressionSyntax>().Where(EndsInAnAssertion)).ShouldBeEmpty();

    /// <summary>
    /// A test that returns at once counts as passed, not as skipped. Use <see cref="SqlServerFactAttribute"/> with
    /// <see cref="SqlServerFixture"/>, or an attribute that sets Skip, such as <see cref="SqliteFactAttribute"/>.
    /// </summary>
    [Fact]
    public void NoTestLeavesWithoutAnAssertion() =>
        Find(root => root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(IsTest).SelectMany(ReturnsBeforeTheFirstAssertion)).ShouldBeEmpty();

    [Theory]
    [InlineData("a?.B.ShouldBe(1)", true)]
    [InlineData("a?.B?.C.ShouldBe(1)", true)]
    [InlineData("a.B(\"b\")?.Value.ShouldNotBeNull()", true)]
    [InlineData("(a?.B).ShouldBe(1)", false)]
    [InlineData("a.ShouldNotBeNull().B.ShouldBe(1)", false)]
    [InlineData("a?.B(x => x.ShouldBe(1))", false)]
    public void TheNullConditionalRule_FindsOnlyTheSkippedAssertions(string code, bool isFound) =>
        SyntaxFactory.ParseExpression(code).DescendantNodesAndSelf().OfType<ConditionalAccessExpressionSyntax>().Any(EndsInAnAssertion).ShouldBe(isFound);

    private static bool EndsInAnAssertion(ConditionalAccessExpressionSyntax access) =>
        access.WhenNotNull is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } } &&
        name.StartsWith("Should", StringComparison.Ordinal);

    private static bool IsTest(MethodDeclarationSyntax method) =>
        method.AttributeLists.SelectMany(l => l.Attributes).Any(a => a.Name.ToString() is var name && (name.EndsWith("Fact", StringComparison.Ordinal) || name.EndsWith("Theory", StringComparison.Ordinal)));

    private static IEnumerable<SyntaxNode> ReturnsBeforeTheFirstAssertion(MethodDeclarationSyntax method) =>
        (method.Body?.Statements ?? [])
            .TakeWhile(s => !s.ToString().Contains("Should", StringComparison.Ordinal))
            .OfType<IfStatementSyntax>()
            .Where(i => i.Statement is ReturnStatementSyntax or BlockSyntax { Statements: [ReturnStatementSyntax] });

    private static List<string> Find(Func<SyntaxNode, IEnumerable<SyntaxNode>> rule)
    {
        var folder = Path.Combine(RepositoryRoot.Path, "src", "Merchello.Tests");
        return Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Select(file => (Path: file, Name: Path.GetRelativePath(folder, file).Replace('\\', '/')))
            .Where(file => !file.Name.StartsWith("bin/", StringComparison.Ordinal) && !file.Name.StartsWith("obj/", StringComparison.Ordinal))
            .AsParallel()
            .SelectMany(file => rule(CSharpSyntaxTree.ParseText(File.ReadAllText(file.Path)).GetRoot())
                .Select(node => $"{file.Name}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}"))
            .Order(StringComparer.Ordinal)
            .ToList();
    }
}
