namespace Merchello.Core.Checkout.Models;

/// <summary>
/// Something a buyer must do before an order can be placed: have an account, or agree to something.
/// The checkout pages and the agent checkout both ask <see cref="FindUnmet"/>, so that they have the same rules.
/// </summary>
/// <param name="Message">What to tell the buyer.</param>
/// <param name="NeedsAccount">True when signing in meets it; false when it is an agreement.</param>
public sealed record CheckoutBuyerRequirement(string Message, bool NeedsAccount)
{
    public static readonly CheckoutBuyerRequirement SubscriptionAccount = new(
        "An account is required to purchase subscription products. Please sign in or create an account.", NeedsAccount: true);

    public static readonly CheckoutBuyerRequirement RecurringBilling = new(
        "You must authorize recurring subscription billing to place this order.", NeedsAccount: false);

    public static readonly CheckoutBuyerRequirement DigitalAccount = new(
        "An account is required to purchase digital products. Please sign in or create an account.", NeedsAccount: true);

    public static readonly CheckoutBuyerRequirement Account = new(
        "An account is required to place an order. Please sign in or create an account.", NeedsAccount: true);

    public static readonly CheckoutBuyerRequirement OrderTerms = new(
        "You must agree to the terms and conditions to place your order.", NeedsAccount: false);

    /// <summary>
    /// What a buyer who is not signed in and has agreed to nothing must still do, in the order to report it.
    /// </summary>
    public static IEnumerable<CheckoutBuyerRequirement> FindUnmet(
        CheckoutSettings? settings,
        bool hasSubscriptions,
        bool hasDigitalProducts)
    {
        if (hasSubscriptions)
        {
            yield return SubscriptionAccount;
            yield return RecurringBilling;
        }

        if (hasDigitalProducts)
        {
            yield return DigitalAccount;
        }

        if (settings?.GuestCheckoutPolicy == GuestCheckoutPolicy.RequireAccount)
        {
            yield return Account;
        }

        if (settings?.OrderTerms is { ShowCheckbox: true, CheckboxRequired: true })
        {
            yield return OrderTerms;
        }
    }
}
