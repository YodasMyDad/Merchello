using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Markets;

[Collection("Integration Tests")]
public class PriceRoundingRuleTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData("0.01", "GBP", "0.01")]
    [InlineData("0.49", "GBP", "0.49")]
    [InlineData("0.50", "GBP", "1")]
    [InlineData("1.49", "GBP", "1")]
    [InlineData("0", "GBP", "0")]
    public void NearestWhole_NeverMakesAProductFree(string price, string currency, string expected) =>
        fixture.GetService<IPriceResolutionService>()
            .ApplyRoundingRule(decimal.Parse(price, System.Globalization.CultureInfo.InvariantCulture), MarketRoundingRule.NearestWhole, currency)
            .ShouldBe(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public void NoRule_MakesAPriceFree()
    {
        var prices = fixture.GetService<IPriceResolutionService>();
        foreach (var rule in Enum.GetValues<MarketRoundingRule>())
        {
            for (var cents = 1; cents <= 300; cents++)
            {
                prices.ApplyRoundingRule(cents / 100m, rule, "GBP").ShouldBeGreaterThan(0m, $"{rule} {cents}");
                prices.ApplyRoundingRule(cents, rule, "JPY").ShouldBeGreaterThan(0m, $"{rule} {cents} yen");
            }
        }
    }
}
