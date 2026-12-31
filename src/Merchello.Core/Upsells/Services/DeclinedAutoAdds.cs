using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Upsells.Models;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// The auto-added products a shopper took out of their basket. Kept on the basket, so the choice also holds after the
/// session ends and on another device.
/// </summary>
internal sealed class DeclinedAutoAdds
{
    private readonly HashSet<(Guid RuleId, Guid ProductId)> _declined;

    private DeclinedAutoAdds(HashSet<(Guid RuleId, Guid ProductId)> declined) => _declined = declined;

    /// <summary>
    /// Whether something is recorded that the basket does not hold yet.
    /// </summary>
    public bool HasNew { get; private set; }

    /// <param name="basket">The basket.</param>
    /// <param name="removedInSession">Removals recorded in the checkout session.</param>
    public static DeclinedAutoAdds Load(Basket basket, IEnumerable<RemovedAutoAddRecord> removedInSession)
    {
        var declined = new DeclinedAutoAdds(Read(basket).Select(r => (r.UpsellRuleId, r.ProductId)).ToHashSet());
        foreach (var record in removedInSession)
        {
            declined.Add(record.UpsellRuleId, record.ProductId);
        }

        return declined;
    }

    /// <summary>
    /// Records that the shopper does not want this product from this rule. Does nothing for a line without a rule.
    /// </summary>
    public void Add(Guid ruleId, Guid? productId)
    {
        if (ruleId != Guid.Empty && productId is { } id && _declined.Add((ruleId, id)))
        {
            HasNew = true;
        }
    }

    /// <summary>
    /// Whether the shopper took this product out, whichever rule had added it.
    /// </summary>
    public bool HasProduct(Guid productId) => _declined.Any(d => d.ProductId == productId);

    public int CountForRule(Guid ruleId) => _declined.Count(d => d.RuleId == ruleId);

    public void Save(Basket basket)
    {
        if (!HasNew)
        {
            return;
        }

        var protectedExtendedData = basket.GetProtectedExtendedData();
        protectedExtendedData[Constants.ExtendedDataKeys.DeclinedAutoAdds] = JsonSerializer.Serialize(
            _declined.Select(d => new RemovedAutoAddRecord { UpsellRuleId = d.RuleId, ProductId = d.ProductId }));
        basket.SetProtectedExtendedData(protectedExtendedData);
    }

    /// <summary>
    /// What the shopper took out of this basket, for a basket that goes on with its products.
    /// </summary>
    public static List<RemovedAutoAddRecord> Read(Basket basket)
    {
        if (!basket.GetProtectedExtendedData().TryGetValue(Constants.ExtendedDataKeys.DeclinedAutoAdds, out var json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<RemovedAutoAddRecord>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
