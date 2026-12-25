using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Microsoft.AspNetCore.Http;

namespace Merchello.Core.DraftOrders.Helpers;

/// <summary>
/// The one place that decides whether a basket is a quote: the basket a draft order's payment link made. The merchant
/// fixed its items, prices, discount and delivery charge, so nothing in checkout may change them.
/// See "Draft orders" in docs/internal/subsystems/multi-store-pricing-and-commerce.md.
/// </summary>
public static class QuotedBasket
{
    /// <summary>Tells the shopper why the items of a quote cannot be changed, and how to shop on.</summary>
    public const string LockedMessage =
        "Your current checkout is locked to a quoted draft order. Clear the basket to start a new cart.";

    /// <summary>
    /// Remembers a guest's own cart while a quote takes its place in the basket cookie.
    /// </summary>
    public const string OwnCartCookie = "MerchOwnBasketId";

    private const string QuoteDiscountSkuPrefix = "DRAFT-DISC-";
    private const string TermsKey = "DraftQuote";

    private static readonly string[] QuoteKeys =
    [
        Constants.ExtendedDataKeys.DraftOrderId,
        Constants.ExtendedDataKeys.DraftOrderNumber,
        Constants.ExtendedDataKeys.DraftOrderQuoteRevision,
        Constants.ExtendedDataKeys.DraftCurrencyCode,
        Constants.ExtendedDataKeys.DraftPricesLocked,
        Constants.ExtendedDataKeys.DraftShippingAmount,
        TermsKey,
        Constants.ExtendedDataKeys.IsTaxExempt
    ];

    /// <summary>
    /// <see cref="IsQuote"/> as a database filter, the other way round: only baskets that are not a quote.
    /// </summary>
    public static Expression<Func<Basket, bool>> IsOrdinary { get; } = basket =>
        basket.ProtectedExtendedDataJson == null ||
        !basket.ProtectedExtendedDataJson.Contains("\"" + Constants.ExtendedDataKeys.DraftOrderId + "\"");

    /// <summary>Whether the basket is a quote.</summary>
    public static bool IsQuote(Basket? basket) =>
        basket?.GetProtectedExtendedData().ContainsKey(Constants.ExtendedDataKeys.DraftOrderId) == true;

    /// <summary>Whether the basket is the quote of this draft order.</summary>
    public static bool IsQuoteFor(Basket? basket, Guid draftOrderId) => GetDraftOrderId(basket) == draftOrderId;

    /// <summary>The draft order behind a quote, or null.</summary>
    public static Guid? GetDraftOrderId(Basket? basket) =>
        basket?.GetProtectedExtendedData().TryGetValue(Constants.ExtendedDataKeys.DraftOrderId, out var value) == true &&
        Guid.TryParse(value, out var id) &&
        id != Guid.Empty
            ? id
            : null;

    /// <summary>The delivery charge the merchant quoted, in store currency, or null for a basket that is not a quote.</summary>
    public static decimal? GetShippingAmount(Basket? basket) =>
        IsQuote(basket) &&
        TryGetAmount(basket!.GetProtectedExtendedData(), Constants.ExtendedDataKeys.DraftShippingAmount, out var amount)
            ? Math.Max(0m, amount)
            : null;

    /// <summary>
    /// Stores in the basket what the merchant promised. Tax is kept as it is quoted here, see <see cref="QuoteTax"/>.
    /// </summary>
    /// <param name="basket">The basket of the quote.</param>
    /// <param name="draft">The draft order.</param>
    /// <param name="settings">The settings of the store.</param>
    /// <param name="toStoreRate">Multiplied by this, an amount of the quote becomes store currency.</param>
    public static void SetTerms(Basket basket, DraftOrder draft, MerchelloSettings settings, decimal toStoreRate) =>
        SetTerms(basket, QuoteTerms.From(draft, settings) with { ToStoreRate = toStoreRate });

    /// <summary>
    /// A basket holds amounts in store currency. This works them out again from the quote, so a quote in another
    /// currency still costs what was quoted after the exchange rate changed.
    /// </summary>
    /// <param name="basket">The quote.</param>
    /// <param name="toStoreRate">Multiplied by this, an amount of the quote becomes store currency.</param>
    /// <param name="storeCurrencyCode">The currency of the store.</param>
    /// <param name="currencyService">Rounds to the currency.</param>
    public static void ApplyExchangeRate(
        Basket basket,
        decimal toStoreRate,
        string storeCurrencyCode,
        ICurrencyService currencyService)
    {
        if (GetTerms(basket) is not { } quote)
        {
            return;
        }

        quote = quote with { ToStoreRate = toStoreRate };
        SetTerms(basket, quote);
        LinesToStoreCurrency(basket, quote, currencyService, storeCurrencyCode);

        var data = basket.GetProtectedExtendedData();
        data[Constants.ExtendedDataKeys.DraftShippingAmount] =
            currencyService.Round(quote.Shipping * toStoreRate, storeCurrencyCode).ToString("G29", CultureInfo.InvariantCulture);
        basket.SetProtectedExtendedData(data);
    }

    /// <summary>
    /// What the merchant promised, or null for an ordinary basket and for a quote that version 2.14.2 put in the basket.
    /// </summary>
    internal static QuoteTerms? GetTerms(Basket? basket) =>
        IsQuote(basket) &&
        basket!.GetProtectedExtendedData().TryGetValue(TermsKey, out var json) &&
        !string.IsNullOrWhiteSpace(json)
            ? JsonSerializer.Deserialize<QuoteTerms>(json)
            : null;

    internal static void SetTerms(Basket basket, QuoteTerms quote)
    {
        var data = basket.GetProtectedExtendedData();
        data[TermsKey] = JsonSerializer.Serialize(quote);
        basket.SetProtectedExtendedData(data);
    }

    internal static void LinesToStoreCurrency(
        Basket basket,
        QuoteTerms quote,
        ICurrencyService currencyService,
        string storeCurrencyCode)
    {
        foreach (var line in basket.LineItems)
        {
            if (IsQuoteDiscount(line))
            {
                line.Amount = -currencyService.Round(quote.Discount * quote.ToStoreRate, storeCurrencyCode);
            }
            else if (IsQuotedLine(line) && line.PresentmentUnitPriceOverride is { } unitPrice)
            {
                line.Amount = currencyService.Round(unitPrice * quote.ToStoreRate, storeCurrencyCode);
            }
        }
    }

    /// <summary>A copy to calculate with, that is an ordinary basket to every other part of the code.</summary>
    internal static Basket CopyWithoutTerms(Basket basket)
    {
        var data = basket.GetProtectedExtendedData();
        data.Remove(TermsKey);
        var copy = new BasketFactory().Create(basket.CustomerId, basket.Currency ?? string.Empty, basket.CurrencySymbol ?? string.Empty);
        copy.PricesIncludeTax = basket.PricesIncludeTax;
        copy.IsTaxExempt = basket.IsTaxExempt;
        copy.SetProtectedExtendedData(data);
        return copy;
    }

    /// <summary>
    /// Shows a quote in the currency it was made in and is paid in. Call this after the shipping country is set, because
    /// that also sets the currency of the country. Does nothing for a basket that is not a quote.
    /// </summary>
    public static void KeepCurrency(Basket? basket, IStorefrontContextService storefrontContext)
    {
        if (IsQuote(basket) && !string.IsNullOrWhiteSpace(basket!.Currency))
        {
            storefrontContext.SetCurrency(basket.Currency);
        }
    }

    /// <summary>The name of the discount line of a quote.</summary>
    public static string GetDiscountSku(string draftNumber) => QuoteDiscountSkuPrefix + draftNumber;

    /// <summary>
    /// Takes out what the merchant did not quote, such as a store promotion or an upsell. Version 2.14.2 could save
    /// those in a quote. Does nothing to a basket that is not a quote.
    /// </summary>
    /// <returns>Whether a line was removed.</returns>
    public static bool RemoveLinesOutsideQuote(Basket basket)
    {
        if (!IsQuote(basket))
        {
            return false;
        }

        var marksItsLines = basket.LineItems.Any(IsQuotedLine);
        return basket.LineItems.RemoveAll(line =>
            line.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.DiscountId) ||
            line.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.AutoAddedByUpsellRule) ||
            (marksItsLines && !IsQuotedLine(line) && !IsQuoteDiscount(line))) > 0;
    }

    /// <summary>
    /// Whether an ordinary basket still holds quoted lines. A recovery link in version 2.14.2 made such baskets.
    /// </summary>
    public static bool HasLeftoverQuoteLines(Basket basket) =>
        basket.LineItems.Any(line => IsQuotedLine(line) || IsQuoteDiscount(line)) && !IsQuote(basket);

    /// <summary>
    /// Ends the quote in a basket that <see cref="HasLeftoverQuoteLines"/>. Items from the catalog stay, without their
    /// quoted price, so the caller must price them again. Bespoke items and the quoted discount go: they have no price
    /// outside the quote.
    /// </summary>
    public static void RemoveLeftoverQuote(Basket basket)
    {
        basket.LineItems.RemoveAll(line =>
            IsQuoteDiscount(line) ||
            (IsQuotedLine(line) && !(line.LineItemType == LineItemType.Product && line.ProductId.HasValue)));
        foreach (var line in basket.LineItems.Where(IsQuotedLine))
        {
            line.ExtendedData.Remove(Constants.ExtendedDataKeys.DraftOrderId);
            line.ExtendedData.Remove(Constants.ExtendedDataKeys.DraftOrderNumber);
            line.ExtendedData.Remove(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency);
            line.PresentmentUnitPriceOverride = null;
            line.FrozenUnitPrice = null;
            line.PriceFrozenAtUtc = null;
        }
    }

    /// <summary>Makes a copy of a quote a quote too. Nothing else that is protected is copied.</summary>
    public static void CopyQuote(Basket source, Basket target)
    {
        if (!IsQuote(source))
        {
            return;
        }

        var sourceData = source.GetProtectedExtendedData();
        var targetData = target.GetProtectedExtendedData();
        foreach (var key in QuoteKeys)
        {
            if (sourceData.TryGetValue(key, out var value))
            {
                targetData[key] = value;
            }
        }

        target.SetProtectedExtendedData(targetData);
    }

    /// <summary>
    /// Remembers a guest's own cart when a quote or the checkout of an agent takes its place in the basket cookie, so the cart
    /// comes back when that is paid or cleared. A signed-in customer's cart is found by their account.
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
        if (basket is not { CustomerId: null, LineItems.Count: > 0 } || IsQuote(basket) || AgentBasket.IsAgentBasket(basket))
        {
            return;
        }

        httpContext.Response.Cookies.Append(
            StorefrontCookieHelper.ResolveCookieName(OwnCartCookie, storeContext),
            basket.Id.ToString(),
            StorefrontCookieHelper.BuildAppendOptions(
                cookies,
                httpContext,
                expires: DateTimeOffset.UtcNow.AddDays(30),
                httpOnly: true));
    }

    private static bool TryGetAmount(IReadOnlyDictionary<string, string> data, string key, out decimal amount)
    {
        amount = 0m;
        return data.TryGetValue(key, out var value) &&
               decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out amount);
    }

    internal static bool IsQuotedLine(LineItem line) =>
        line.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DraftOrderId, out var value) &&
        !string.IsNullOrWhiteSpace(value.UnwrapJsonElement()?.ToString());

    internal static bool IsQuoteDiscount(LineItem line) =>
        line.LineItemType == LineItemType.Discount &&
        line.Sku?.StartsWith(QuoteDiscountSkuPrefix, StringComparison.OrdinalIgnoreCase) == true;
}
