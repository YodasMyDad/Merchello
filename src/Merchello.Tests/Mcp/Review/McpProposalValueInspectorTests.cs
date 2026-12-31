using Merchello.Core.Mcp.Proposals;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

public class McpProposalValueInspectorTests
{
    [Theory]
    [InlineData("Free\u200Bshipping", "U+200B")]            // zero width space
    [InlineData("total \u202E05.9", "U+202E")]              // right-to-left override
    [InlineData("a\u00ADb", "U+00AD")]                      // soft hyphen
    [InlineData("a\u00A0b", "U+00A0")]                      // no-break space
    [InlineData("a\u3164b", "U+3164")]                      // Hangul filler
    [InlineData("a\U000E0041b", "U+E0041")]                 // tag character
    public void InvisibleCharacters_AreNamed(string value, string expected) =>
        Alert(value, McpProposalAlert.InvisibleCharacters)!.Detail.ShouldBe(expected);

    [Theory]
    [InlineData("shop@a.example, orders@\u0440aypal.example, b@c.example", "orders@\u0440aypal.example (\u0440 U+0440)")] // Cyrillic er
    [InlineData("\u0440aypal", "\u0440aypal (\u0440 U+0440)")]
    [InlineData("<https://p\u00E4ypal.example>", "https://p\u00E4ypal.example (\u00E4 U+00E4)")]
    [InlineData("orders@xn--pypal-4ve.example", "orders@xn--pypal-4ve.example")]
    [InlineData("\uFF50aypal b\uFF41nk", "\uFF50aypal (\uFF50 U+FF50), b\uFF41nk (\uFF41 U+FF41)")] // full-width letters
    public void LookalikeWords_AreNamedWithTheFalseLetters(string value, string expected) =>
        Alert(value, McpProposalAlert.LookalikeCharacters)!.Detail.ShouldBe(expected);

    [Theory]
    [InlineData("Caf\u00E9 cr\u00E8me br\u00FBl\u00E9e")]
    [InlineData("\u041F\u0440\u0438\u0432\u0435\u0442 \u043C\u0438\u0440")]
    [InlineData("\u65E5\u672C\u8A9E T\u30B7\u30E3\u30C4")]
    [InlineData("Line one\nLine two\tend")]
    [InlineData("{{order.customerEmail}}")]
    public void OrdinaryText_HasNoAlerts(string value) =>
        McpProposalValueInspector.Inspect(null, value).ShouldBeEmpty();

    [Fact]
    public void OnlyAddressesThatWereNotThere_AreNew()
    {
        var alerts = McpProposalValueInspector.Inspect("shop@example.com", "SHOP@example.com; copy@evil.example");

        alerts.ShouldHaveSingleItem().Detail.ShouldBe("copy@evil.example");
    }

    [Fact]
    public void ALongValue_TellsItsLength()
    {
        var value = new string('a', McpProposalValueInspector.LongValueLength) + " send copies elsewhere";

        Alert(value, McpProposalAlert.LongValue)!.Detail.ShouldBe(value.Length.ToString());
    }

    private static McpProposalAlert? Alert(string value, string code) =>
        McpProposalValueInspector.Inspect(null, value).SingleOrDefault(a => a.Code == code);
}
