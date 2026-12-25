using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Protocols.UCP;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>A quote or the checkout of an agent takes the place of a guest's cart. Only that cart comes back later.</summary>
public class OwnCartCookieTests
{
    [Theory]
    [InlineData("own", true, true)]
    [InlineData("own", false, true)]
    [InlineData("agent", true, false)]
    [InlineData("agent", false, false)]
    [InlineData("quote", true, false)]
    [InlineData("quote", false, false)]
    public void OnlyTheGuestsOwnCart_IsRemembered(string current, bool byQuote, bool expected)
    {
        var basket = new Basket { Id = Guid.NewGuid(), LineItems = [new LineItem { Id = Guid.NewGuid() }] };
        if (current == "agent")
        {
            AgentBasket.SetAgentBasket(basket);
        }
        else if (current == "quote")
        {
            var data = basket.GetProtectedExtendedData();
            data[Constants.ExtendedDataKeys.DraftOrderId] = Guid.NewGuid().ToString();
            basket.SetProtectedExtendedData(data);
        }

        var http = new DefaultHttpContext();
        if (byQuote)
        {
            QuotedBasket.RememberOwnCart(basket, http, null, null);
        }
        else
        {
            AgentBasket.RememberOwnCart(basket, http, null!, null);
        }

        http.Response.Headers.SetCookie.ToString().Contains(basket.Id.ToString()).ShouldBe(expected);
    }
}
