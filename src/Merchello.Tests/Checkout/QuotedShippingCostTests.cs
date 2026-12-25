using Merchello.Core.Checkout.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>The delivery price that was shown counts for half an hour, however often the page asks for it again.</summary>
public class QuotedShippingCostTests
{
    private static readonly DateTime Now = DateTime.UtcNow;

    [Theory]
    [InlineData(5, 8, 29, "so:a", "basket", 5)] // Raised: the promise counts
    [InlineData(0, 8, 29, "so:a", "basket", 0)] // Free is a promise too
    [InlineData(5, 3, 29, "so:a", "basket", 3)] // Lowered: the shopper gets it
    [InlineData(5, 8, 31, "so:a", "basket", 8)]
    [InlineData(5, 8, 29, "so:b", "basket", 8)]
    [InlineData(5, 8, 29, "so:a", "other", 8)]
    public void NewQuote_KeepsTheLowerPriceWhileItIsPromised(
        int earlier, int current, int minutesAgo, string earlierOption, string earlierBasket, int expected)
    {
        var shown = new QuotedShippingCost(earlier, Now.AddMinutes(-minutesAgo), earlierOption, earlierBasket);

        var quote = new QuotedShippingCost(current, Now, "so:a", "basket", RatesIncludeTax: true).KeepLowerPriceOf(shown);

        quote.Cost.ShouldBe(expected);
        quote.RatesIncludeTax.ShouldBeTrue();
        quote.QuotedAt.ShouldBe(expected == earlier ? shown.QuotedAt : Now, "a promise is not extended by asking again");
    }

    [Fact]
    public void FirstQuote_IsTheCurrentPrice()
    {
        var quote = new QuotedShippingCost(8m, Now, "so:a", "basket");

        quote.KeepLowerPriceOf(null).ShouldBe(quote);
    }
}
