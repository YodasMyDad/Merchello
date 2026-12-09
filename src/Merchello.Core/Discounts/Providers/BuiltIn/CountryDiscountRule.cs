using Merchello.Core.Discounts.Providers.Interfaces;
using Merchello.Core.Discounts.Providers.Models;

namespace Merchello.Core.Discounts.Providers.BuiltIn;

public class CountryDiscountRule : IDiscountRuleProvider
{
    public string Alias => "country";
    public string DisplayName => "Country (Billing / Shipping)";
    public string Description => "Matches when the customer's shipping or billing country code is in the configured list (usable on any discount category).";
    public IReadOnlyList<string> SettingKeys => ["addressType", "countryCodes"];

    public DiscountRuleEvaluationResult Evaluate(DiscountRuleEvaluationContext context)
    {
        if (!context.Settings.TryGetValue("countryCodes", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return DiscountRuleEvaluationResult.Match(context.CandidateLineItems);
        }

        var allowedCountries = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var addressType = context.Settings.TryGetValue("addressType", out var at) ? at.Trim().ToLowerInvariant() : "shipping";
        var countryCode = addressType == "billing"
            ? context.DiscountContext.BillingAddress?.CountryCode
            : context.DiscountContext.ShippingAddress?.CountryCode;

        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return DiscountRuleEvaluationResult.Fail("Customer country is required for this discount.");
        }

        return allowedCountries.Contains(countryCode.Trim())
            ? DiscountRuleEvaluationResult.Match(context.CandidateLineItems)
            : DiscountRuleEvaluationResult.Fail($"Country '{countryCode}' does not qualify for this discount.");
    }
}
