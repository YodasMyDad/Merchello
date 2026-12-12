using Merchello.Controllers;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Models;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// C-05: the store-prefixed reset-password page must link back to its own store's home and checkout,
/// never to the default store's root URLs.
/// </summary>
public class PostAuditPasswordResetStoreUrlTests
{
    [Theory]
    [InlineData("/uk", "/uk/checkout", "/uk/")]
    [InlineData(null, "/checkout", "/")]
    public async Task C05_ResetPasswordPage_PopulatesStoreScopedCheckoutAndHomeUrls(
        string? stashedStorePrefix,
        string expectedCheckoutUrl,
        string expectedStoreHomeUrl)
    {
        var httpContext = new DefaultHttpContext();
        if (stashedStorePrefix != null)
        {
            // What MerchelloStoreContextMiddleware stashes for a /uk/checkout/reset-password request
            httpContext.Items[StoreRoutingHelper.StashedPathPrefixItemKey] = stashedStorePrefix;
        }

        var controller = new CheckoutPasswordResetController(Mock.Of<ICheckoutMemberService>())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };

        var result = await controller.Index(email: null, token: null, CancellationToken.None);

        var model = result.ShouldBeOfType<ViewResult>().Model.ShouldBeOfType<PasswordResetViewModel>();
        model.CheckoutBaseUrl.ShouldBe(expectedCheckoutUrl);
        model.StoreHomeUrl.ShouldBe(expectedStoreHomeUrl);
    }
}
