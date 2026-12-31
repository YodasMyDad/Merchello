using Merchello.Core;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Storefront.Services.Interfaces;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace Merchello.Filters;

/// <summary>
/// Shows the checkout of an agent in the agent's currency and for the agent's country, on the checkout only. The visitor's
/// own choice for the rest of the shop stays as it was. Costs an ordinary checkout nothing but the look at a cookie.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class AgentCheckoutContextAttribute : ActionFilterAttribute
{
    public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        var services = context.HttpContext.RequestServices;
        var storeContext = services.GetService<IStoreContext>();
        var marked = request.Cookies[StorefrontCookieHelper.ResolveCookieName(AgentBasket.CheckoutCookie, storeContext)];
        if (!string.IsNullOrEmpty(marked) &&
            marked == request.Cookies[StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext)])
        {
            var basket = await services.GetRequiredService<ICheckoutService>().GetBasket(
                new GetBasketParameters(),
                context.HttpContext.RequestAborted);
            if (AgentBasket.IsAgentBasket(basket))
            {
                // The page shows the details of the agent's buyer to whoever has the link
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                context.HttpContext.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
                services.GetRequiredService<IStorefrontContextService>().UseForThisRequest(
                    basket!.Currency ?? string.Empty,
                    basket.ShippingAddress?.CountryCode,
                    basket.ShippingAddress?.CountyState?.RegionCode);
            }
        }

        await next();
    }
}
