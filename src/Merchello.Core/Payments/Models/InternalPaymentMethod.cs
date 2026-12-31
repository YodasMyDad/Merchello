namespace Merchello.Core.Payments.Models;

/// <summary>
/// Payment methods that record a payment without taking money. Only staff and the shop itself use them. The checkout
/// page and the agent checkout both ask <see cref="GetRefusal"/>, so that no buyer or agent can pay with them.
/// </summary>
public static class InternalPaymentMethod
{
    /// <summary>
    /// Why a buyer or an agent may not pay with this method, or null when they may.
    /// </summary>
    public static string? GetRefusal(string? providerAlias, string? methodAlias, PaymentIntegrationType integrationType)
    {
        if (IsAlias(providerAlias, Constants.PaymentProviders.Aliases.Manual) &&
            IsAlias(methodAlias, Constants.PaymentProviders.Aliases.Manual) &&
            integrationType == PaymentIntegrationType.DirectForm)
        {
            return "Manual offline payments cannot be submitted from storefront checkout.";
        }

        if (IsAlias(providerAlias, Constants.PaymentProviders.Aliases.Zero))
        {
            return "Zero-value orders must be completed via the zero-total checkout flow.";
        }

        return IsAlias(providerAlias, Constants.PaymentProviders.Aliases.GiftCard)
            ? "Gift cards must be applied via the gift card checkout endpoint."
            : null;
    }

    private static bool IsAlias(string? alias, string expected) =>
        string.Equals(alias, expected, StringComparison.OrdinalIgnoreCase);
}
