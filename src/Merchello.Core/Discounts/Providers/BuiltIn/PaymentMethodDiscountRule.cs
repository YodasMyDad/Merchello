using Merchello.Core.Discounts.Providers.Interfaces;
using Merchello.Core.Discounts.Providers.Models;

namespace Merchello.Core.Discounts.Providers.BuiltIn;

public class PaymentMethodDiscountRule : IDiscountRuleProvider
{
    public string Alias => "payment-method";
    public string DisplayName => "Payment Method";
    public string Description => "Matches when checkout uses one of the specified payment providers or method aliases.";
    public IReadOnlyList<string> SettingKeys => ["providerAliases", "methodAliases"];

    public DiscountRuleEvaluationResult Evaluate(DiscountRuleEvaluationContext context)
    {
        var providerSet = ParseCsv(context.Settings, "providerAliases");
        var methodSet = ParseCsv(context.Settings, "methodAliases");
        if (providerSet.Count == 0 && methodSet.Count == 0)
        {
            return DiscountRuleEvaluationResult.Match(context.CandidateLineItems);
        }

        var selectedProvider = context.DiscountContext.SelectedPaymentProviderAlias?.Trim();
        var selectedMethod = context.DiscountContext.SelectedPaymentMethodAlias?.Trim();

        var providerMatch = providerSet.Count == 0 ||
                            (!string.IsNullOrWhiteSpace(selectedProvider) && providerSet.Contains(selectedProvider));
        var methodMatch = methodSet.Count == 0 ||
                          (!string.IsNullOrWhiteSpace(selectedMethod) && methodSet.Contains(selectedMethod));

        return providerMatch && methodMatch
            ? DiscountRuleEvaluationResult.Match(context.CandidateLineItems)
            : DiscountRuleEvaluationResult.Fail("Selected payment method does not qualify for this discount.");
    }

    private static HashSet<string> ParseCsv(Dictionary<string, string> settings, string key)
    {
        if (!settings.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
