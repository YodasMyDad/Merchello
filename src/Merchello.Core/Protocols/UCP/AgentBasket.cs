using System.Linq.Expressions;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Microsoft.AspNetCore.Http;

namespace Merchello.Core.Protocols.UCP;

/// <summary>
/// The one place that decides whether a basket is the checkout of an agent. The agent and the buyer who opens its link
/// share this one basket, so it is never merged into the buyer's own basket or copied.
/// </summary>
public static class AgentBasket
{
    /// <summary>
    /// Remembers a guest's own cart while the checkout of an agent takes its place in the basket cookie.
    /// </summary>
    public const string OwnCartCookie = QuotedBasket.OwnCartCookie;

    /// <summary>
    /// Holds the ID of the agent's checkout in the basket cookie, so that other baskets need no look-up. Without it the
    /// checkout is only shown in the visitor's own currency.
    /// </summary>
    public const string CheckoutCookie = "MerchAgentCheckout";

    private const string Mark = "\"" + Constants.ExtendedDataKeys.CheckoutChannel + "\":\"" + ProtocolAliases.Ucp + "\"";

    /// <summary>
    /// <see cref="IsAgentBasket"/> as a database filter, the other way round: only baskets that shoppers filled themselves.
    /// </summary>
    public static Expression<Func<Basket, bool>> IsOwnBasket { get; } = basket =>
        basket.ProtectedExtendedDataJson == null || !basket.ProtectedExtendedDataJson.Contains(Mark);

    /// <summary>Whether an agent made this basket.</summary>
    public static bool IsAgentBasket(Basket? basket) =>
        basket?.GetProtectedExtendedData().TryGetValue(Constants.ExtendedDataKeys.CheckoutChannel, out var channel) == true &&
        string.Equals(channel, ProtocolAliases.Ucp, StringComparison.OrdinalIgnoreCase);

    /// <summary>Marks a basket as the checkout of an agent.</summary>
    public static void SetAgentBasket(Basket basket)
    {
        var data = basket.GetProtectedExtendedData();
        data[Constants.ExtendedDataKeys.CheckoutChannel] = ProtocolAliases.Ucp;
        basket.SetProtectedExtendedData(data);
    }

    /// <summary>On a line: the protocol of the agent that added it.</summary>
    internal const string LineProtocolKey = "UcpProtocol";

    /// <summary>On a line: the agent that added it.</summary>
    internal const string LineAgentKey = "UcpAgentId";

    /// <summary>Makes a copy of an agent's line an ordinary one.</summary>
    internal static void ForgetAgent(LineItem copy)
    {
        copy.ExtendedData.Remove(LineProtocolKey);
        copy.ExtendedData.Remove(LineAgentKey);
    }

    /// <summary>
    /// Remembers a guest's own cart when the checkout of an agent takes its place in the basket cookie, so the cart comes
    /// back when that is paid or cleared. A signed-in customer's cart is found by their account.
    /// </summary>
    /// <param name="basket">The basket this browser had, or null.</param>
    /// <param name="httpContext">The current request.</param>
    /// <param name="cookies">The store's cookie settings.</param>
    /// <param name="storeContext">The current store.</param>
    public static void RememberOwnCart(
        Basket? basket,
        HttpContext httpContext,
        StorefrontCookieSettings? cookies,
        IStoreContext? storeContext)
    {
        QuotedBasket.RememberOwnCart(basket, httpContext, cookies, storeContext);
    }

    /// <summary>
    /// The email address decides whose order it is. A signed-in buyer's own one is for their payment only: it stays in their
    /// browser's session, so the agent can still pay for its own buyer.
    /// </summary>
    public static bool KeepsEmail(Basket basket, bool isEmailOfMember) =>
        isEmailOfMember && !string.IsNullOrWhiteSpace(basket.BillingAddress?.Email) && IsAgentBasket(basket);

    /// <summary>
    /// Whether the shop's checkout page still shows this checkout. While somebody is paying it does not expire.
    /// </summary>
    public static bool IsOpen(ProtocolSession session) => session.Status switch
    {
        ProtocolSessionStatuses.Completed or ProtocolSessionStatuses.Canceled => false,
        ProtocolSessionStatuses.CompleteInProgress or ProtocolSessionStatuses.BuyerIsPaying => true,
        _ => session.ExpiresAtUtc > DateTimeOffset.UtcNow
    };
}
