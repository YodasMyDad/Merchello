using Merchello.Core.Customers.Models;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// The marketing preference of two customer records of one person: an opt-out counts until the person opts in after it.
/// </summary>
internal static class MarketingConsentMerge
{
    /// <summary>
    /// Settles the preference when one of the two opted out last. False when neither did, so the opt-in rules apply.
    /// </summary>
    public static bool TryKeepLatestOptOut(Customer source, Customer target)
    {
        if (IsOptOut(source) && !IsLater(target, source))
        {
            target.AcceptsMarketing = false;
            target.AcceptsMarketingUpdatedAtUtc = source.AcceptsMarketingUpdatedAtUtc;
            target.MarketingConsentSource = source.MarketingConsentSource;
            target.MarketingOptInLevel = source.MarketingOptInLevel;
            return true;
        }

        return IsOptOut(target) && !IsLater(source, target);
    }

    /// <summary>
    /// The date is only set when somebody makes a choice, so a "no" without a date means that nobody was asked.
    /// </summary>
    public static bool IsOptOut(Customer customer) =>
        customer is { AcceptsMarketing: false, AcceptsMarketingUpdatedAtUtc: not null } &&
        customer.MarketingOptInLevel != MarketingOptInLevel.PendingConfirmation;

    private static bool IsLater(Customer customer, Customer other) =>
        customer.AcceptsMarketingUpdatedAtUtc > other.AcceptsMarketingUpdatedAtUtc;
}
