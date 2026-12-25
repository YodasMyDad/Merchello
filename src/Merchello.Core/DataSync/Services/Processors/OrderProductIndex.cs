namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Finds the product of an order line by its SKU, or else by its title. A SKU or title that several products have does not
/// say which one was sold, so the line is then not linked: a guess would give it the cost and the tax group of another product.
/// </summary>
internal sealed class OrderProductIndex
{
    private readonly Dictionary<string, List<OrderProduct>> _bySku = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<OrderProduct>> _byFullTitle = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<OrderProduct>> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _ties = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The SKUs and titles that fitted several products, with the number of lines that were not linked because of that.
    /// </summary>
    public IReadOnlyDictionary<string, int> Ties => _ties;

    public void Add(OrderProduct product, string? rootName, string? name)
    {
        AddKey(_bySku, product.Sku?.Trim(), product);
        AddKey(_byFullTitle, DataSyncHelpers.NormalizeCatalogLookupKey($"{rootName} {name}"), product);
        AddKey(_byName, DataSyncHelpers.NormalizeCatalogLookupKey(name), product);
    }

    public OrderProduct? Find(string lineName, string? sku, out bool isFoundBySku)
    {
        var withSku = string.IsNullOrWhiteSpace(sku) ? [] : _bySku.GetValueOrDefault(sku.Trim(), []);
        isFoundBySku = withSku.Count == 1;
        if (isFoundBySku)
        {
            return withSku[0];
        }

        // With a shared SKU, the title may still say which of its products it is
        var withTitle = FindByTitle(lineName)
            .Where(p => withSku.Count == 0 || withSku.Contains(p))
            .ToList();
        if (withTitle.Count == 1)
        {
            return withTitle[0];
        }

        if (withSku.Count > 1 || withTitle.Count > 1)
        {
            var label = withSku.Count > 1 ? $"SKU '{sku!.Trim()}'" : $"title '{lineName}'";
            _ties[label] = _ties.GetValueOrDefault(label) + 1;
        }

        return null;
    }

    private List<OrderProduct> FindByTitle(string lineName)
    {
        foreach (var title in Titles(lineName))
        {
            var key = DataSyncHelpers.NormalizeCatalogLookupKey(title);
            if (!string.IsNullOrEmpty(key) &&
                (_byFullTitle.TryGetValue(key, out var products) || _byName.TryGetValue(key, out products)))
            {
                return products;
            }
        }

        return [];
    }

    private static IEnumerable<string> Titles(string lineName)
    {
        yield return lineName;

        var dash = lineName.LastIndexOf(" - ", StringComparison.Ordinal);
        if (dash <= 0)
        {
            yield break;
        }

        var title = lineName[..dash];
        var variant = lineName[(dash + 3)..];
        yield return $"{title} {variant}";

        var parts = variant.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2)
        {
            yield return $"{title} {parts[1]} {parts[0]}";
        }
    }

    private static void AddKey(Dictionary<string, List<OrderProduct>> index, string? key, OrderProduct product)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        if (!index.TryGetValue(key, out var products))
        {
            index[key] = products = [];
        }

        products.Add(product);
    }
}
