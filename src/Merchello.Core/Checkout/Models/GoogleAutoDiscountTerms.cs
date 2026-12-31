namespace Merchello.Core.Checkout.Models;

/// <summary>
/// What Google promised the shopper for one product. Kept on the basket line, because the discount depends on the price
/// of that line and has to follow it.
/// </summary>
internal sealed record GoogleAutoDiscountTerms
{
    /// <summary>
    /// The signed price for one unit, which the shopper saw at Google. Null when the token holds no price.
    /// </summary>
    public decimal? Price { get; init; }

    /// <summary>
    /// The currency of <see cref="Price"/>. Null means the store currency.
    /// </summary>
    public string? CurrencyCode { get; init; }

    /// <summary>
    /// Used only when there is no price, or no exchange rate for it.
    /// </summary>
    public int Percentage { get; init; }

    public string DiscountCode { get; init; } = string.Empty;

    public string OfferId { get; init; } = string.Empty;
}
