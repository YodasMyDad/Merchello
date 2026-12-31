using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The site answers in the language of the page, also to its own requests. Amounts are the same in every language.
/// </summary>
[Collection("Integration Tests")]
public sealed class NumbersInAnotherCultureTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly CultureInfo _previous = CultureInfo.CurrentCulture;

    public void Dispose() => CultureInfo.CurrentCulture = _previous;

    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    [InlineData("da-DK")]
    public async Task DiscountFromAnAdvert_LeavesTheRestOfThePriceToADiscountCode(string culture)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        var checkout = fixture.GetService<ICheckoutService>();
        var discounts = fixture.GetService<ICheckoutDiscountService>();
        var builder = fixture.CreateDataBuilder();
        var product = builder.CreateProduct("Lamp", builder.CreateProductRoot("Lamp"), 100m);
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        (await fixture.GetService<IDiscountService>().CreateAsync(new CreateDiscountParameters
        {
            Name = "Ten percent", Code = "TEN", Method = DiscountMethod.Code, Category = DiscountCategory.AmountOffProducts,
            ValueType = DiscountValueType.Percentage, Value = 10m, StartsAt = DateTime.UtcNow.AddMinutes(-5),
            CanCombineWithProductDiscounts = true, CanCombineWithOrderDiscounts = true, CanCombineWithShippingDiscounts = true
        })).Success.ShouldBeTrue();
        var basket = checkout.CreateBasket();
        await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(product, 1), "US");
        await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        (await discounts.ApplyGoogleAutoDiscountAsync(new ApplyGoogleAutoDiscountParameters
        {
            Basket = basket, LinkedSku = product.Sku!, DiscountPercentage = 13, DiscountedPrice = 87.50m, CurrencyCode = basket.Currency, DiscountCode = "ADVERT", OfferId = "offer"
        })).Success.ShouldBeTrue();
        var applied = await discounts.ApplyDiscountCodeAsync(basket, "TEN", "US");

        applied.Success.ShouldBeTrue(string.Join("; ", applied.Messages.Select(m => m.Message)));
        applied.ResultObject!.LineItems.Count(li => li.LineItemType == LineItemType.Discount).ShouldBe(2);
        applied.ResultObject.Discount.ShouldBe(21.25m);
        applied.ResultObject.AdjustedSubTotal.ShouldBe(78.75m);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    public void CompletedAgentSession_SplitsGoodsAndDeliveryTheSame(string culture)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        // 100.00 for goods, and delivery of 12.00 that includes 20% tax
        var invoice = new Invoice
        {
            CurrencyCode = "GBP", StoreCurrencyCode = "GBP", PricesIncludeTax = true, SubTotal = 100m, Tax = 22m, Total = 132m,
            Orders = [new Order { ShippingCost = 12m }],
            ExtendedData = new Dictionary<string, object> { [Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = 20.0m }
        };

        var totals = UcpCompletedCheckout.MapTotals(invoice, "GBP", fixture.GetService<ICurrencyService>());

        totals.Total.ShouldBe(13200);
        totals.Subtotal.ShouldBe(10000);
        totals.Fulfillment.ShouldBe(1000);
    }
}
