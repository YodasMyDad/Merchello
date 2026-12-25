using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// The lookup of a customer's own cart, on the database the tests run on. See also QuoteOwnCartHttpTests.
/// </summary>
[Collection("Integration Tests")]
public class QuotedBasketLookupTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public QuotedBasketLookupTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomerCart_IsNeverTheirQuote(bool hasOwnCart)
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer("quote-and-cart@example.com");
        await data.SaveChangesAsync();
        var ownCart = hasOwnCart ? await SaveBasketAsync(customer.Id, draftOrderId: null) : null;
        await SaveBasketAsync(customer.Id, draftOrderId: Guid.NewGuid());
        _fixture.MockHttpContext.HttpContext!.Items.Clear(); // The next request

        var found = await _fixture.GetService<ICheckoutService>().GetBasket(new GetBasketParameters { CustomerId = customer.Id });

        (found?.Id).ShouldBe(ownCart?.Id);
    }

    private async Task<Basket> SaveBasketAsync(Guid customerId, Guid? draftOrderId)
    {
        var checkout = _fixture.GetService<ICheckoutService>();
        var basket = checkout.CreateBasket("USD", "$", customerId);
        if (draftOrderId is { } id)
        {
            var quote = basket.GetProtectedExtendedData();
            quote[Constants.ExtendedDataKeys.DraftOrderId] = id.ToString();
            basket.SetProtectedExtendedData(quote);
        }

        await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        return basket;
    }
}
