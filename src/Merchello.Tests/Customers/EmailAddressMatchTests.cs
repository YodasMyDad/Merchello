using Merchello.Core.Customers.Services;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

public class EmailAddressMatchTests
{
    [Theory]
    [InlineData("jo@shop.example", "jo@shop.example", true)]
    [InlineData(" Jo@Shop.example ", "jo@shop.EXAMPLE", true)]
    [InlineData("jo@straße.example", "jo@strasse.example", false)]
    [InlineData("jæn@shop.example", "jaen@shop.example", false)]
    [InlineData("ｊo@shop.example", "jo@shop.example", false)] // A full-width letter
    [InlineData("j\u200Bo@shop.example", "jo@shop.example", false)] // An invisible space
    [InlineData("", "", false)]
    [InlineData(null, null, false)]
    [InlineData("jo@shop.example", null, false)]
    public void OnlyTheSameAddressMatches(string? first, string? second, bool isSame) =>
        EmailAddressMatch.IsSame(first, second).ShouldBe(isSame);
}
