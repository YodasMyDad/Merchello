using Merchello.Core.Accounting.Models;
using Merchello.Core.Tax.Providers.Models;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// Matches the tax a provider returned to line items, by line item ID and otherwise by SKU.
/// </summary>
internal static class ProviderLineTaxes
{
    public static Dictionary<Guid, decimal> ByLineItemId(
        IReadOnlyCollection<LineItem> lineItems,
        IReadOnlyCollection<LineTaxResult> lineResults)
    {
        var lineIds = lineItems.Select(li => li.Id).ToHashSet();
        var idsBySku = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon && !string.IsNullOrWhiteSpace(li.Sku))
            .GroupBy(li => li.Sku!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new Queue<Guid>(g.Select(li => li.Id)), StringComparer.OrdinalIgnoreCase);

        var taxes = new Dictionary<Guid, decimal>();
        foreach (var lineResult in lineResults)
        {
            if (lineResult.LineItemId is { } id && lineIds.Contains(id))
            {
                taxes[id] = lineResult.TaxAmount;
            }
            else if (!string.IsNullOrWhiteSpace(lineResult.Sku) &&
                     idsBySku.TryGetValue(lineResult.Sku, out var ids) &&
                     ids.TryDequeue(out var idBySku))
            {
                taxes[idBySku] = lineResult.TaxAmount;
            }
        }

        return taxes;
    }
}
