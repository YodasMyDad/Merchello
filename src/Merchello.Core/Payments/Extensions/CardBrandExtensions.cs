namespace Merchello.Core.Payments.Extensions;

/// <summary>
/// Names of card brands for shoppers and staff. Every gateway has its own spelling, for example "mastercard" (Stripe) and
/// "MASTER_CARD" (Braintree).
/// </summary>
internal static class CardBrandExtensions
{
    /// <summary>
    /// The brand as shoppers know it. An unknown one is shown as the gateway wrote it.
    /// </summary>
    internal static string ToCardBrandName(this string? brand) =>
        brand?.Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant() switch
        {
            "visa" => "Visa",
            "mastercard" => "Mastercard",
            "amex" or "americanexpress" => "American Express",
            "discover" => "Discover",
            "diners" or "dinersclub" or "dinersclubinternational" => "Diners Club",
            "jcb" => "JCB",
            "unionpay" or "chinaunionpay" => "UnionPay",
            "maestro" or "ukmaestro" => "Maestro",
            _ => brand ?? "Card"
        };
}
