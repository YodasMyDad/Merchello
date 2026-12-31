using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Finds the existing product for a group of rows: by the product ID of our own export, by its URL, by the handle it was
/// imported with, and by the handle our export writes for it.
/// </summary>
internal sealed class ProductRootMatcher
{
    private readonly Dictionary<Guid, ProductRootIndexEntry> _byId;
    private readonly ILookup<string, ProductRootIndexEntry> _byUrl;
    private readonly ILookup<string, ProductRootIndexEntry> _byShopifyHandle;
    private readonly ILookup<string, ProductRootIndexEntry> _byExportedHandle;
    private readonly HashSet<Guid>? _allowedRootIds;
    private readonly HashSet<Guid> _matched = [];
    private readonly HashSet<string> _newHandles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, int> _handlesPerId;

    public ProductRootMatcher(
        ProductRootIndex index,
        IReadOnlyCollection<ProductRowGroup> groups,
        HashSet<Guid>? allowedRootIds)
    {
        var products = index.Products;
        _byId = products.ToDictionary(p => p.Id);
        _byUrl = Index(p => p.RootUrl?.Trim('/'));
        _byShopifyHandle = Index(p => p.ShopifyHandle);
        _byExportedHandle = Index(p => p.ExportedHandle);
        _allowedRootIds = allowedRootIds;
        _handlesPerId = groups.Where(g => g.ProductId.HasValue).GroupBy(g => g.ProductId!.Value).ToDictionary(g => g.Key, g => g.Count());

        ILookup<string, ProductRootIndexEntry> Index(Func<ProductRootIndexEntry, string?> key) =>
            products.Where(p => !string.IsNullOrWhiteSpace(key(p))).ToLookup(p => key(p)!.Trim(), StringComparer.OrdinalIgnoreCase);
    }

    public ProductRootMatch Match(ProductRowGroup group, string targetUrl)
    {
        var rowNumber = group.Rows[0].RowNumber;
        var (product, problem) = Find(group, targetUrl);
        if (problem != null)
        {
            return new ProductRootMatch(null, problem);
        }

        if (product == null)
        {
            // Created by this import, unless an earlier product of the file already took the handle
            return new ProductRootMatch(null, _newHandles.Add(group.Handle) ? null : Collision(group));
        }

        if (_allowedRootIds != null && !_allowedRootIds.Contains(product.Id))
        {
            return new ProductRootMatch(null, new ProductImportProblem("cross_store_product_conflict",
                $"Product handle '{group.Handle}' already belongs to another store and cannot be modified from this store.", rowNumber, IsError: true));
        }

        return _matched.Add(product.Id)
            ? new ProductRootMatch(product.Id)
            : new ProductRootMatch(null, Collision(group));
    }

    private static ProductImportProblem Collision(ProductRowGroup group) =>
        new("product_handle_collision",
            $"The file has two different products with the handle '{group.Handle}'. Only the first one was imported. Give the other one its own handle.",
            group.Rows[0].RowNumber, "Handle", IsError: true);

    private (ProductRootIndexEntry? Product, ProductImportProblem? Problem) Find(ProductRowGroup group, string targetUrl)
    {
        if (group.ProductId is { } id && _byId.TryGetValue(id, out var byId) && IsSameProduct(group, byId))
        {
            return (byId, null);
        }

        var handle = group.Handle.Trim();
        var direct = _byUrl[targetUrl.Trim('/')].Concat(_byUrl[handle.Trim('/')]).Concat(_byShopifyHandle[handle]).ToList();
        // The last part of a URL is a weak clue, so another value has to confirm it. A file that makes a new product gives it a title.
        var candidates = direct
            .Concat(_byExportedHandle[handle].Where(p => IsAllowed(p) && (HasSku(group, p) || HasTitle(group, p) || group.Rows.All(r => r.Get("Title") == null))))
            .DistinctBy(p => p.Id)
            .ToList();
        if (candidates.Count <= 1)
        {
            return (candidates.FirstOrDefault(), null);
        }

        var titles = group.Rows.Select(r => r.Get("Title")).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var bySku = candidates.Where(p => HasSku(group, p)).ToList();
        var byTitle = candidates.Where(p => HasTitle(group, p)).ToList();
        var byHandle = Only(_byUrl[targetUrl.Trim('/')]) ?? Only(_byUrl[handle.Trim('/')]) ?? Only(direct);
        // Without a SKU, the title and the handle must not point to different products
        var product = bySku.FirstOrDefault() ??
                      (byTitle.Count == 0 ? byHandle : byHandle == null ? Only(byTitle) : byTitle.Find(p => p.Id == byHandle.Id));
        if (product == null || bySku.Count > 1 || (titles > 1 && _byExportedHandle[handle].Count() > 1))
        {
            return (null, new ProductImportProblem("product_handle_ambiguous",
                $"{candidates.Count} products have the handle '{handle}' and the file does not say which one it means, so its rows were skipped. " +
                $"Export the products again and keep the \"{ProductExportCells.ProductIdHeader}\" column.",
                group.Rows[0].RowNumber, "Handle", IsError: true));
        }

        return (product, null);

        static ProductRootIndexEntry? Only(IEnumerable<ProductRootIndexEntry> products) =>
            products.DistinctBy(p => p.Id).Take(2).ToList() is [{ } only] ? only : null;
    }

    /// <summary>
    /// The handle may have been edited in the shop since the export. A row that was copied to make a new product also
    /// carries the old ID, but with another handle, title and SKU.
    /// </summary>
    private bool IsSameProduct(ProductRowGroup group, ProductRootIndexEntry product) =>
        string.Equals(group.Handle.Trim(), product.ExportedHandle.Trim(), StringComparison.OrdinalIgnoreCase) ||
        (_handlesPerId[product.Id] == 1 && (HasTitle(group, product) || HasSku(group, product)));

    private bool IsAllowed(ProductRootIndexEntry product) => _allowedRootIds?.Contains(product.Id) != false;

    private static bool HasSku(ProductRowGroup group, ProductRootIndexEntry product) =>
        product.Skus.Count > 0 && group.Rows.Any(r => r.Get("VariantSku") is { } sku && product.Skus.Contains(sku));

    private static bool HasTitle(ProductRowGroup group, ProductRootIndexEntry product) =>
        group.Rows.Any(r => r.Get("Title") is { } title && DataSyncCellComparer.SameText(title, product.RootName));
}
