using System.Globalization;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Services;

/// <summary>
/// Finds out what a renewal was paid for. A provider can bill a renewal before the customer changes the subscription and
/// report it afterwards, so the terms of today may not be the ones that were paid.
/// </summary>
/// <param name="Terms">What the order is made from.</param>
/// <param name="HoldReason">Why staff have to look at the order first. Null when it can be sent.</param>
/// <param name="Note">What staff should know about an amount that is not the expected one.</param>
/// <param name="StartsPeriod">Whether a new period begins. Otherwise only the payment is recorded, with an order on hold.</param>
internal sealed record SubscriptionPaidTerms(SubscriptionRenewalTerms Terms, string? HoldReason, string? Note = null, bool StartsPeriod = true)
{
    // Not every provider makes its invoice at the exact start of the period, and some report only the day of it
    private static readonly TimeSpan BillingMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BillingDayMargin = TimeSpan.FromDays(1);
    private static readonly TimeSpan SkipMargin = TimeSpan.FromMinutes(1);

    // A discount in the provider's dashboard is the merchant's own decision, so the order is sent, also when it leaves nothing
    // to pay for a regular renewal. An amount below a tenth of the price is more likely for something else, or a mistake.
    // Waiting costs a click then, and sending costs the goods.
    private const decimal HardlyPaidShare = 0.1m;

    // PayPal bills these in whole units, although they have decimals elsewhere
    private static readonly string[] WholeUnitCurrencies = ["HUF", "TWD"];

    private const string Unreserved = "Nothing is sent and no stock is reserved until you release this order.";

    public static SubscriptionPaidTerms Find(
        Subscription subscription,
        SubscriptionWebhookData data,
        ICurrencyService currencyService,
        DateTime now)
    {
        var current = subscription.GetRenewalTerms();
        if (data.IsBetweenPeriods)
        {
            var note = $"The payment provider charged {(data.Amount is { } charged ? Format(charged) : "an amount")} in the middle of a period, for a change that was made there. This is not a renewal.";
            return new SubscriptionPaidTerms(
                current,
                $"{note} Release this order only when something extra should be sent. No stock is reserved for it.",
                note,
                StartsPeriod: false);
        }

        if (IsMaybeForSkippedDelivery(subscription, data))
        {
            const string note = "The payment provider sent a bill of nothing that can be for a skipped delivery or free time, and not for a renewal.";
            return new SubscriptionPaidTerms(
                current,
                $"{note} Check there whether this order should be sent. {Unreserved}",
                note,
                StartsPeriod: false);
        }

        if (!subscription.IsBilledAsOneAmount() && data.Quantity is > 0)
        {
            return Settle(current with { Quantity = data.Quantity.Value });
        }

        // A change that waits for an answer can apply at any time, also one that the customer took back. A replaced one no longer
        // can when the renewal was billed later.
        List<SubscriptionRenewalTerms> possible =
        [
            current,
            .. subscription.GetPendingRenewalTerms() is { } pending
                ? [pending with { ReplacedAtUtc = subscription.GetPendingRenewalChange()?.RequestedAtUtc }]
                : Array.Empty<SubscriptionRenewalTerms>(),
            .. subscription.GetReplacedRenewalTerms(now)
                .Where(terms => data.CurrentPeriodStartUtc == null || IsReplacedSinceBilling(terms, subscription, data, now)),
            .. subscription.GetWithdrawnRenewalTerms().Where(terms => GetTotals(terms)[0] != GetTotals(current)[0])
        ];

        if (data.Amount is not { } amount)
        {
            return new SubscriptionPaidTerms(
                current,
                possible.Any(IsRecentOtherOrder)
                    ? $"The subscription was changed around the time of this renewal, and the payment provider did not report what was paid. Check there which quantity and address were paid for. {Unreserved}"
                    : null);
        }

        var matches = FindMatches(possible);
        if (matches.Count == 0)
        {
            return possible.Any(IsRecentOtherOrder)
                ? new SubscriptionPaidTerms(
                    current,
                    $"This renewal was paid with {Format(amount)} instead of {Format(GetTotals(current)[0])}, and the subscription was changed not long ago. Check at the payment provider which quantity and address were paid for. {Unreserved}")
                : Settle(current);
        }

        var quantities = matches.Select(terms => terms.Quantity).Distinct().ToList();
        if (quantities.Count > 1)
        {
            return new SubscriptionPaidTerms(
                current,
                $"The subscription was changed around the time of this renewal, and the {Format(amount)} that was paid is the price for a quantity of {string.Join(" and of ", quantities)}. Check at the payment provider which one was paid for. {Unreserved}");
        }

        // The terms of today come first, then the latest ones
        var paid = matches[0];
        if (IsSameDelivery(paid, current))
        {
            return new SubscriptionPaidTerms(
                paid with { ShippingAddress = current.ShippingAddress, ShippingDetails = current.ShippingDetails },
                null);
        }

        return new SubscriptionPaidTerms(
            paid,
            $"The delivery address was changed after this renewal was billed. The {Format(amount)} that was paid includes delivery to the old address, which is on this order. Check where to send it. {Unreserved}");

        // An approval link that was not used for so long is no reason to doubt every discounted renewal
        bool IsRecentOtherOrder(SubscriptionRenewalTerms terms) =>
            (terms.Quantity != current.Quantity || !IsSameDelivery(terms, current)) &&
            (terms.ReplacedAtUtc == null || terms.ReplacedAtUtc >= now - SubscriptionRenewalExtensions.ReplacedTermsRetention);

        List<SubscriptionRenewalTerms> FindMatches(List<SubscriptionRenewalTerms> all)
        {
            var exact = all.Where(terms => GetTotals(terms).Contains(amount)).ToList();
            return exact.Count > 0 || !WholeUnitCurrencies.Contains(subscription.CurrencyCode, StringComparer.OrdinalIgnoreCase)
                ? exact
                : all
                    .Where(terms => GetTotals(terms).Any(total => Math.Round(total, 0, MidpointRounding.AwayFromZero) == amount))
                    .ToList();
        }

        // There is only one order this can be for, whatever was paid
        SubscriptionPaidTerms Settle(SubscriptionRenewalTerms terms)
        {
            var totals = GetTotals(terms);
            if (data.Amount is not { } received || totals[0] <= 0m || totals.Contains(received))
            {
                return new SubscriptionPaidTerms(terms, null);
            }

            if (received <= 0m && !data.IsRegularRenewal)
            {
                const string nothing = "Nothing was paid for this renewal. Check at the payment provider whether it should be sent.";
                return new SubscriptionPaidTerms(terms, $"{nothing} {Unreserved}", nothing);
            }

            // Merchello does not know what a price that is managed at the provider should be, nor the tax or delivery that a
            // provider added to a subscription from before the terms were kept
            if (terms.Shipping is { Mode: RenewalShippingMode.InPlanPrice } || (terms.Shipping == null && received > totals[0]))
            {
                return new SubscriptionPaidTerms(
                    terms,
                    null,
                    received <= 0m ? "Nothing was paid for this renewal. The payment provider may have applied a discount or a credit." : null);
            }

            var note = $"This renewal was paid with {Format(received)} instead of {Format(totals[0])}. The payment provider may have applied a discount or a credit.";
            // Version 2.14.2 and older could save Braintree's price for all items as the price of one
            var isPriceOfAll = terms.Shipping == null && received == Round(terms.UnitAmount);
            return received > 0m && received < totals[0] * HardlyPaidShare && !isPriceOfAll
                ? new SubscriptionPaidTerms(
                    terms,
                    $"{note} That is less than a tenth of the price. Check at the payment provider whether it should be sent. {Unreserved}",
                    note)
                : new SubscriptionPaidTerms(terms, null, note);
        }

        // The first one is the price. The provider may add tax to a price without it, such as with Stripe Tax.
        List<decimal> GetTotals(SubscriptionRenewalTerms terms)
        {
            var product = Round(terms.UnitAmount * terms.Quantity);
            var total = Round(product + terms.ShippingAmount);
            var addedTax = terms.IsTaxIncluded ? 0m : Round(product * ((terms.Shipping?.ProductTaxRate ?? 0m) / 100m));
            return addedTax > 0m ? [total, total + addedTax] : [total];
        }

        decimal Round(decimal value) => currencyService.Round(value, subscription.CurrencyCode);

        string Format(decimal value) =>
            $"{value.ToString("F" + currencyService.GetDecimalPlaces(subscription.CurrencyCode), CultureInfo.InvariantCulture)} {subscription.CurrencyCode}";
    }

    /// <summary>
    /// Whether nothing was charged because a delivery was skipped. The provider's bill for that ends on the date until which
    /// it was skipped. The next renewal starts then, and one from before the skip ended a whole period earlier. Only a renewal
    /// that was billed at the moment of the skip ends then as well, so a bill for exactly one period is left in doubt.
    /// </summary>
    public static bool IsForSkippedDelivery(Subscription subscription, SubscriptionWebhookData data) =>
        data.Amount is <= 0m &&
        GetSkipDates(subscription, data).Any(until => IsSameTime(data.CurrentPeriodEndUtc, until)) &&
        (data.HasNoPrice ||
         data.CurrentPeriodStartUtc is not { } start ||
         !IsSameTime(GetNextDate(subscription, start), data.CurrentPeriodEndUtc));

    /// <summary>
    /// Whether a bill of nothing can be for a skipped delivery although it does not end on the known date. A discount or a
    /// credit is no reason for doubt, as long as the bill is for a period from before or after the skip.
    /// </summary>
    private static bool IsMaybeForSkippedDelivery(Subscription subscription, SubscriptionWebhookData data)
    {
        if (data.Amount is not <= 0m)
        {
            return false;
        }

        var skips = GetSkipDates(subscription, data)
            .Where(until => data.CurrentPeriodStartUtc is not { } start || start < until - SkipMargin)
            .ToList();
        if (data.HasNoPrice)
        {
            return skips.Count > 0 || subscription.GetRenewalTotal() > 0m;
        }

        return skips.Any(until =>
            data.CurrentPeriodEndUtc is not { } end ||
            GetNextDate(subscription, end) > until + SkipMargin ||
            // There is an order for this period already
            IsSameTime(data.CurrentPeriodStartUtc, subscription.CurrentPeriodStart));
    }

    private static IEnumerable<DateTime> GetSkipDates(Subscription subscription, SubscriptionWebhookData data) =>
        new[] { data.SkippedUntilUtc, subscription.NextDeliverySkippedUntilUtc }.OfType<DateTime>();

    private static DateTime GetNextDate(Subscription subscription, DateTime from) =>
        SubscriptionFactory.ComputeNextPeriodDate(from, subscription.BillingInterval, subscription.BillingIntervalCount);

    private static bool IsSameTime(DateTime? first, DateTime? second) =>
        first is { } one && second is { } other && (one - other).Duration() <= SkipMargin;

    /// <summary>
    /// Whether the renewal that is reported may have been billed before these terms were replaced.
    /// </summary>
    public static bool IsReplacedSinceBilling(
        SubscriptionRenewalTerms terms,
        Subscription subscription,
        SubscriptionWebhookData data,
        DateTime now)
    {
        var billedAt = data.CurrentPeriodStartUtc ?? subscription.CurrentPeriodEnd ?? now;
        var margin = data.CurrentPeriodStartUtc is { } start && start.TimeOfDay != TimeSpan.Zero ? BillingMargin : BillingDayMargin;
        return terms.ReplacedAtUtc >= (billedAt < now ? billedAt : now) - margin;
    }

    // A delivery that is not charged costs the same everywhere, so the price says nothing about where it goes
    private static bool IsSameDelivery(SubscriptionRenewalTerms terms, SubscriptionRenewalTerms current) =>
        terms.Shipping is not { Mode: RenewalShippingMode.Charged } ||
        (IsSameText(terms.Shipping.CountryCode, current.Shipping?.CountryCode) &&
         IsSameText(terms.Shipping.RegionCode, current.Shipping?.RegionCode) &&
         (terms.ShippingAddress == null ||
          current.ShippingAddress == null ||
          terms.ShippingAddress.IsSamePostalCode(current.ShippingAddress)));

    private static bool IsSameText(string? first, string? second) =>
        string.Equals(first?.Trim() ?? string.Empty, second?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
}
