using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DigitalProducts.Services;

/// <summary>
/// Finds the digital products inside bundles, and records them on the line that sells the bundle. The record says what the
/// buyer paid for, also after the merchant changes the bundle. Optional parts are not in the box.
/// </summary>
internal static class BundleDigitalParts
{
    /// <summary>
    /// The digital products in each bundle as it is now, also those of a bundle inside it. The list is empty for a bundle
    /// without any. A product that is not a bundle is not in the result.
    /// </summary>
    public static async Task<Dictionary<Guid, List<ProductRoot>>> LoadAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
        IEnumerable<Guid> productIds,
        CancellationToken ct)
    {
        var requested = productIds.ToHashSet();
        if (requested.Count == 0)
        {
            return [];
        }

        var partsByBundle = new Dictionary<Guid, List<(Guid ProductId, Guid? DigitalRootId)>>();
        Dictionary<Guid, ProductRoot> digitalRoots = [];
        List<Guid> bundles = [];
        using (var scope = scopeProvider.CreateScope())
        {
            digitalRoots = await scope.ExecuteWithContextAsync(async db =>
            {
                bundles = await db.Products
                    .AsNoTracking()
                    .Where(p => requested.Contains(p.Id) && p.IsBundle)
                    .Select(p => p.Id)
                    .ToListAsync(ct);
                var seen = new HashSet<Guid>(bundles);
                var bundleIds = bundles;
                while (bundleIds.Count > 0)
                {
                    var rows = await db.ProductBundleComponents
                        .AsNoTracking()
                        .Where(c => bundleIds.Contains(c.BundleProductId) && c.BundleProduct!.IsBundle && !c.IsOptional && c.Quantity > 0)
                        .OrderBy(c => c.SortOrder)
                        .Select(c => new
                        {
                            c.BundleProductId,
                            c.ComponentProductId,
                            c.ComponentProduct!.IsBundle,
                            c.ComponentProduct.ProductRootId,
                            c.ComponentProduct.ProductRoot.IsDigitalProduct
                        })
                        .ToListAsync(ct);
                    foreach (var bundle in rows.GroupBy(r => r.BundleProductId))
                    {
                        partsByBundle[bundle.Key] = bundle
                            .Select(r => (r.ComponentProductId, r.IsDigitalProduct ? r.ProductRootId : (Guid?)null))
                            .ToList();
                    }

                    bundleIds = rows.Where(r => r.IsBundle && seen.Add(r.ComponentProductId)).Select(r => r.ComponentProductId).ToList();
                }

                var rootIds = partsByBundle.Values.SelectMany(parts => parts).Select(p => p.DigitalRootId).OfType<Guid>().Distinct().ToList();
                return rootIds.Count == 0
                    ? []
                    : await db.RootProducts.AsNoTracking().Where(r => rootIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
            });
            scope.Complete();
        }

        var result = new Dictionary<Guid, List<ProductRoot>>();
        foreach (var productId in bundles)
        {
            var roots = new List<ProductRoot>();
            Collect(productId, roots, []);
            result[productId] = roots;
        }

        return result;

        void Collect(Guid bundleId, List<ProductRoot> roots, HashSet<Guid> visited)
        {
            if (!visited.Add(bundleId) || !partsByBundle.TryGetValue(bundleId, out var parts))
            {
                return;
            }

            foreach (var (productId, digitalRootId) in parts)
            {
                if (digitalRootId is { } rootId && digitalRoots.TryGetValue(rootId, out var root) && !roots.Contains(root))
                {
                    roots.Add(root);
                }

                Collect(productId, roots, visited);
            }
        }
    }

    /// <summary>
    /// Records the digital parts of its bundle on each line. Use it for lines that are being sold, never for the lines of an
    /// order that exists. Returns whether any line has a digital part.
    /// </summary>
    public static async Task<bool> MarkAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
        IReadOnlyCollection<LineItem> lineItems,
        CancellationToken ct)
    {
        var digitalParts = await LoadAsync(scopeProvider, lineItems.Select(li => li.ProductId).OfType<Guid>(), ct);
        foreach (var lineItem in lineItems)
        {
            Record(lineItem, digitalParts);
        }

        return digitalParts.Values.Any(parts => parts.Count > 0);
    }

    /// <summary>
    /// Records the parts from <see cref="LoadAsync"/> on a line. A line with a digital part is still sent, but its buyer needs
    /// an account. A bundle without one gets an empty record, so a part that is added later is not given to this buyer.
    /// </summary>
    public static void Record(LineItem lineItem, IReadOnlyDictionary<Guid, List<ProductRoot>> digitalParts)
    {
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.HasDigitalPart);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.DigitalPartIds);
        if (lineItem.ProductId is not { } productId || !digitalParts.TryGetValue(productId, out var parts))
        {
            return;
        }

        lineItem.ExtendedData[Constants.ExtendedDataKeys.DigitalPartIds] = JsonSerializer.Serialize(parts.Select(p => p.Id));
        if (parts.Count > 0)
        {
            lineItem.ExtendedData[Constants.ExtendedDataKeys.HasDigitalPart] = true;
        }
    }

    /// <summary>
    /// The digital products that were in the bundle when this line was sold, or null when the line has no record.
    /// </summary>
    public static List<Guid>? GetRecordedIds(LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DigitalPartIds, out var value) ||
            value.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<List<Guid>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The recorded digital products that still exist.
    /// </summary>
    public static async Task<Dictionary<Guid, ProductRoot>> LoadRecordedAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
        IEnumerable<Guid> rootIds,
        CancellationToken ct)
    {
        var ids = rootIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        using var scope = scopeProvider.CreateScope();
        var roots = await scope.ExecuteWithContextAsync(async db =>
            await db.RootProducts.AsNoTracking().Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct));
        scope.Complete();
        return roots;
    }
}
