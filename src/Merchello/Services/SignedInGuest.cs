using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;

namespace Merchello.Services;

/// <summary>
/// A member whose earlier orders are not linked to the account goes on with the basket of the guest in this browser. On a
/// shared computer that can have details of somebody else, also when the member signed in on another page than checkout.
/// </summary>
internal static class SignedInGuest
{
    /// <returns>The basket to go on with. It is another object when details were removed.</returns>
    public static async Task<Basket> RemoveDetailsOfSomeoneElseAsync(
        ICheckoutService checkoutService,
        Basket basket,
        string? memberEmail,
        CancellationToken ct)
    {
        if (basket.CustomerId != null || string.IsNullOrWhiteSpace(memberEmail))
        {
            return basket;
        }

        var isRemoved = await checkoutService.RemoveDetailsOfSomeoneElseAsync(
            new RemoveDetailsOfSomeoneElseParameters { BasketId = basket.Id, Email = memberEmail }, ct);
        return isRemoved
            ? await checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basket.Id }, ct) ?? basket
            : basket;
    }
}
