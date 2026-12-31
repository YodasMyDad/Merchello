using System.Text.RegularExpressions;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shared;

/// <summary>
/// Razor takes <c>word@word</c> for an email address and prints it, so <c>contact us@if (…)</c> never runs. Write
/// <c>us@{ if (…) { … } }</c> or <c>us@(Model.Name)</c>.
/// </summary>
public partial class RazorAddressTests
{
    [Fact]
    public void NoView_HasCodeThatRazorTakesForAnEmailAddress()
    {
        var root = RepositoryRoot.Path;
        var views = Directory.GetFiles(Path.Combine(root, "src"), "*.cshtml", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.Contains("/bin/") && !path.Contains("/obj/") && !path.Contains("/node_modules/"))
            .ToList();
        views.Count.ShouldBeGreaterThan(50);

        views.SelectMany(view => FindPrintedCode(File.ReadAllText(Path.Combine(root, view))).Select(code => $"{view}: {code}")).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("contact us@if (true) { }", "us@if")]
    [InlineData("items@foreach (var x in y) { }", "items@foreach")]
    [InlineData("Order@Model.Number is ready", "Order@Model.Number")]
    [InlineData("size4@total", "size4@total")]
    [InlineData("""<a href="/order/x@item.Id">""", "x@item.Id")]
    public void PrintedCode_IsFound(string view, string code) => FindPrintedCode(view).ShouldBe([code]);

    [Theory]
    [InlineData("contact us@{ if (true) { } } or us@(Model.Name)")]
    [InlineData("@Model.Symbol@amount and @item.Name.Trim()@label and @(a)@b")]
    [InlineData("you@example.com, npm/bootstrap@5.3.2 and @@media")]
    public void OtherText_IsNoFault(string view) => FindPrintedCode(view).ShouldBeEmpty();

    /// <summary>
    /// A letter or digit before the <c>@</c> and a letter after it. When the word before belongs to an expression
    /// (<c>@Model.Symbol@amount</c>), Razor has already left the text and the second <c>@</c> works.
    /// </summary>
    private static IEnumerable<string> FindPrintedCode(string view) =>
        Pattern().Matches(view)
            .Where(m => !m.Value.StartsWith('@') && !m.Value.EndsWith("@example.com", StringComparison.Ordinal))
            .Select(m => m.Value);

    [GeneratedRegex(@"@?[\p{L}\p{N}_.]*[\p{L}\p{N}]@[\p{L}_][\w.]*\b")]
    private static partial Regex Pattern();
}
