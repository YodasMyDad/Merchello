using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Merchello.Core.Reviews.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// The products, customers and orders that the reviews of one batch may point to. A long import can lose them while it runs, and
/// the database takes one review per customer and product.
/// </summary>
internal sealed class ReviewLinks
{
    private readonly Dictionary<(Guid? StoreId, Guid ProductRootId, Guid CustomerId), Guid> _reviews;
    private readonly HashSet<Guid> _customerIds;
    private readonly HashSet<Guid> _invoiceIds;
    private readonly HashSet<Guid> _productRootIds;
    private readonly Guid? _defaultStoreId;

    private ReviewLinks(
        Dictionary<(Guid? StoreId, Guid ProductRootId, Guid CustomerId), Guid> reviews,
        HashSet<Guid> customerIds,
        HashSet<Guid> invoiceIds,
        HashSet<Guid> productRootIds,
        Guid? defaultStoreId)
    {
        _reviews = reviews;
        _customerIds = customerIds;
        _invoiceIds = invoiceIds;
        _productRootIds = productRootIds;
        _defaultStoreId = defaultStoreId;
    }

    /// <summary>
    /// Call in the write scope that saves the batch. Nothing it returns can be deleted before that scope ends.
    /// </summary>
    /// <param name="defaultStoreId">The store that reviews without a store belong to, when the import is for that store.</param>
    public static async Task<ReviewLinks> LoadAsync(
        MerchelloDbContext db,
        IEnumerable<Guid?> customers,
        IEnumerable<Guid?> invoices,
        IEnumerable<Guid?> productRoots,
        Guid? defaultStoreId,
        CancellationToken ct)
    {
        // Everyone locks in the same order, so that two imports cannot wait for each other
        var customerIds = customers.OfType<Guid>().Distinct().Order().ToList();
        var invoiceIds = invoices.OfType<Guid>().Distinct().Order().ToList();
        var productRootIds = productRoots.OfType<Guid>().Distinct().Order().ToList();
        foreach (var id in customerIds)
        {
            await SqlServerRowLock.AcquireAsync<Customer>(db, id, ct);
        }

        foreach (var id in invoiceIds)
        {
            await SqlServerRowLock.AcquireAsync<Invoice>(db, id, ct);
        }

        foreach (var id in productRootIds)
        {
            await SqlServerRowLock.AcquireAsync<ProductRoot>(db, id, ct);
        }

        var knownCustomerIds = await db.Customers
            .AsNoTracking()
            .Where(c => customerIds.Contains(c.Id) && !c.IsAnonymized)
            .Select(c => c.Id)
            .ToHashSetAsync(ct);
        var knownInvoiceIds = await db.Invoices
            .AsNoTracking()
            .Where(i => invoiceIds.Contains(i.Id))
            .Select(i => i.Id)
            .ToHashSetAsync(ct);
        var knownProductRootIds = await db.RootProducts
            .AsNoTracking()
            .Where(p => productRootIds.Contains(p.Id))
            .Select(p => p.Id)
            .ToHashSetAsync(ct);
        var reviews = await db.ProductReviews
            .AsNoTracking()
            .Where(r => r.CustomerId != null && customerIds.Contains(r.CustomerId.Value))
            .Select(r => new { r.Id, r.StoreId, r.ProductRootId, r.CustomerId })
            .ToListAsync(ct);

        // A customer can have one with the default store and an older one without a store
        var taken = new Dictionary<(Guid? StoreId, Guid ProductRootId, Guid CustomerId), Guid>();
        foreach (var review in reviews)
        {
            taken.TryAdd((review.StoreId ?? defaultStoreId, review.ProductRootId, review.CustomerId!.Value), review.Id);
        }

        return new ReviewLinks(taken, knownCustomerIds, knownInvoiceIds, knownProductRootIds, defaultStoreId);
    }

    public Guid? KeepCustomer(Guid? id) => id is { } customerId && _customerIds.Contains(customerId) ? id : null;

    public Guid? KeepInvoice(Guid? id) => id is { } invoiceId && _invoiceIds.Contains(invoiceId) ? id : null;

    public bool HasProduct(Guid productRootId) => _productRootIds.Contains(productRootId);

    /// <summary>
    /// The reviews that cannot be saved, because the shop saved a review of the same customer and product after
    /// <see cref="LoadAsync"/>. Only possible on SQL Server.
    /// </summary>
    public static async Task<HashSet<Guid>> FindLateDuplicatesAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<ProductReview> unsaved,
        CancellationToken ct)
    {
        var ids = unsaved.Select(r => r.Id).ToHashSet();
        var customerIds = unsaved.Select(r => r.CustomerId).OfType<Guid>().Distinct().ToList();
        var taken = (await db.ProductReviews
                .AsNoTracking()
                .Where(r => r.CustomerId != null && customerIds.Contains(r.CustomerId.Value))
                .Select(r => new { r.Id, r.StoreId, r.ProductRootId, r.CustomerId })
                .ToListAsync(ct))
            .Where(r => !ids.Contains(r.Id))
            .Select(r => (r.StoreId, r.ProductRootId, r.CustomerId))
            .ToHashSet();
        return unsaved.Where(r => taken.Contains((r.StoreId, r.ProductRootId, r.CustomerId))).Select(r => r.Id).ToHashSet();
    }

    /// <summary>
    /// Takes the place of the one review that a customer can have for a product.
    /// </summary>
    /// <returns><c>false</c> when another review has it.</returns>
    public bool TryTake(Guid reviewId, Guid? storeId, Guid productRootId, Guid? customerId) =>
        customerId is not { } id ||
        _reviews.TryAdd((storeId ?? _defaultStoreId, productRootId, id), reviewId) ||
        _reviews[(storeId ?? _defaultStoreId, productRootId, id)] == reviewId;

    /// <summary>
    /// Leaves the place that a review had, because it moves to another product or customer.
    /// </summary>
    public void Leave(ProductReview review)
    {
        if (review.CustomerId is { } customerId)
        {
            _reviews.Remove((review.StoreId ?? _defaultStoreId, review.ProductRootId, customerId));
        }
    }
}
