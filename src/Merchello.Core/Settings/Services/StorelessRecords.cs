using System.Linq.Expressions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Auditing.Models;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.Discounts.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Markets.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Seo.Models;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Webhooks.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Settings.Services;

/// <summary>
/// Records that were saved without a store, most of them from before there were several. They belong to the default store,
/// so they would move to another store when that one becomes the default. Then they get the ID of their own store first.
/// Provider accounts, saved cards and API keys are not here: without a store they are for all stores.
/// </summary>
internal static class StorelessRecords
{
    private const int MaxNamedDuplicates = 3;
    private const int ChunkSize = 200;

    private static readonly List<Kind> Kinds =
    [
        Unique("return", (Return r) => r.RmaNumber, r => r.RmaNumber),
        Unique("gift card", (GiftCard g) => g.Code, g => g.Code),
        Unique("discount", (Discount d) => d.Code, d => d.Name),
        Unique("discount code", (DiscountCouponCode c) => c.Code, c => c.Code),
        Unique("market", (Market m) => m.Alias, m => m.Name),
        Unique("price list", (PriceList p) => p.Alias, p => p.Name),
        Unique("product feed", (ProductFeed f) => f.Slug, f => f.Name),
        Unique("selling plan group", (SellingPlanGroup g) => g.MerchantCode, g => g.Name),
        Unique("order status", (CustomOrderStatus s) => s.Alias, s => s.Name),
        Unique("document template", (DocumentTemplate t) => t.Alias, t => t.Name),
        Unique("shipping tax override", (ShippingTaxOverride o) => new { o.CountryCode, o.RegionCode }, o => o.CountryCode),
        Unique("redirect", (UrlRedirect r) => new { r.CultureKey, r.SourcePath }, r => r.SourcePath),
        Unique(
            "back in stock request",
            (BackInStockSubscription s) => new { s.ProductId, s.NormalizedEmail },
            s => s.Email,
            s => s.Status == BackInStockSubscriptionStatus.Active),
        Unique(
            "imported review",
            (ProductReview r) => new { r.SourceProvider, r.ExternalReviewId },
            r => r.AuthorName,
            r => r.ExternalReviewId != null),

        // Nobody can rename these, so the ones that the store has twice are changed first
        Of<Invoice>(),
        Of<DraftOrder>(),
        Of<ReturnReason>(),

        Of<AbandonedCheckout>(),
        Of<Basket>(),
        Of<DataSyncRun>(),
        Of<EmailConfiguration>(),
        Of<McpActionProposal>(),
        Of<McpApiKey>(),
        Of<McpOAuthGrant>(),
        Of<OutboundDelivery>(),
        Of<ProductSyncRun>(),
        Of<ProtocolSession>(),
        Of<ReviewInvitation>(),
        Of<Subscription>(),
        Of<UpsellRule>(),
        Of<WebhookSubscription>(),

        // The history of a key for all stores, and an erasure that waits to be finished, are for all stores too
        Of<AuditTrailEntry>(e => e.EntityType != "CommerceApiKey"),
        Of<DataSyncSession>(s => s.SourceAdapterAlias != DataSyncPendingErasures.Alias)
    ];

    /// <summary>The kinds that are unique in their store and so are compared first.</summary>
    internal static IEnumerable<Type> CheckedTypes => Kinds
        .Where(k => k.FindDuplicatesAsync != null)
        .Select(k => k.Type)
        .Concat([typeof(Invoice), typeof(DraftOrder), typeof(ReturnReason)]);

    /// <summary>
    /// Gives the records without a store to the store that they belong to. Call in the write transaction that changes the
    /// default store.
    /// </summary>
    /// <returns>
    /// The records that the store has twice, once without a store. The caller must not save then: the database takes only
    /// one of them.
    /// </returns>
    public static async Task<List<string>> AssignAsync(MerchelloDbContext db, Guid storeId, CancellationToken ct)
    {
        List<string> duplicates = [];
        foreach (var kind in Kinds)
        {
            if (kind.FindDuplicatesAsync != null)
            {
                duplicates.AddRange(await kind.FindDuplicatesAsync(db, storeId, ct));
            }
        }

        if (duplicates.Count > 0)
        {
            return duplicates;
        }

        await RenumberOrdersAsync(db, storeId, ct);
        await RenumberDraftOrdersAsync(db, storeId, ct);
        await MergeReturnReasonsAsync(db, storeId, ct);
        await UnlinkSecondReviewsAsync(db, storeId, ct);
        foreach (var kind in Kinds)
        {
            await kind.AssignAsync(db, storeId, ct);
        }

        // An imported order can miss the store that its invoice has
        await db.Orders
            .Where(o => o.StoreId == null)
            .ExecuteUpdateAsync(
                s => s.SetProperty(o => o.StoreId, o => db.Invoices.Where(i => i.Id == o.InvoiceId).Select(i => i.StoreId).FirstOrDefault()),
                ct);
        return [];
    }

    /// <summary>
    /// The first store counts its orders from the start again while another store is the default. The older order gets another
    /// number, and a note with the old one.
    /// </summary>
    private static async Task RenumberOrdersAsync(MerchelloDbContext db, Guid storeId, CancellationToken ct)
    {
        var twice = await db.Invoices
            .Where(i => i.StoreId == null && db.Invoices.Any(o => o.StoreId == storeId && o.InvoiceNumber == i.InvoiceNumber))
            .Select(i => i.Id)
            .ToListAsync(ct);
        if (twice.Count == 0)
        {
            return;
        }

        var numbers = (await db.Invoices.Where(i => i.StoreId == null || i.StoreId == storeId).Select(i => i.InvoiceNumber).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nowUtc = DateTime.UtcNow;
        foreach (var ids in twice.Chunk(ChunkSize))
        {
            foreach (var invoice in await db.Invoices.Where(i => ids.Contains(i.Id)).ToListAsync(ct))
            {
                var oldNumber = invoice.InvoiceNumber;
                invoice.InvoiceNumber = TakeFreeNumber(numbers, oldNumber);
                invoice.DateUpdated = nowUtc;
                invoice.Notes.Add(new InvoiceNote
                {
                    DateCreated = nowUtc,
                    Author = "System",
                    Description = $"The number of this order was {oldNumber}. It changed when another default store was chosen, because the store has a newer order with that number."
                });
            }

            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Every store gets the usual return reasons when it has none. The ones of the store stay, also for older returns.
    /// </summary>
    private static async Task MergeReturnReasonsAsync(MerchelloDbContext db, Guid storeId, CancellationToken ct)
    {
        var twice = await db.ReturnReasons
            .Where(r => r.StoreId == null)
            .Join(db.ReturnReasons.Where(r => r.StoreId == storeId), r => r.Name, r => r.Name, (old, kept) => new { OldId = old.Id, KeptId = kept.Id })
            .ToListAsync(ct);
        foreach (var reason in twice)
        {
            await db.Set<ReturnLineItem>()
                .Where(l => l.ReturnReasonId == reason.OldId)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.ReturnReasonId, reason.KeptId), ct);
            await db.ReturnReasons.Where(r => r.Id == reason.OldId).ExecuteDeleteAsync(ct);
        }
    }

    private static string TakeFreeNumber(HashSet<string> taken, string number)
    {
        var suffix = 1;
        while (!taken.Add($"{number}-{suffix}"))
        {
            suffix++;
        }

        return $"{number}-{suffix}";
    }

    /// <summary>
    /// Draft orders of a shop with one store have no store. Their numbers started again when it got a second one.
    /// </summary>
    private static async Task RenumberDraftOrdersAsync(MerchelloDbContext db, Guid storeId, CancellationToken ct)
    {
        var drafts = await db.DraftOrders
            .AsNoTracking()
            .Where(d => d.StoreId == null || d.StoreId == storeId)
            .Select(d => new { d.Id, d.StoreId, d.DraftNumber })
            .ToListAsync(ct);
        var numbers = drafts.Where(d => d.StoreId != null).Select(d => d.DraftNumber).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var twice = drafts.Where(d => d.StoreId == null && numbers.Contains(d.DraftNumber)).ToList();
        numbers.UnionWith(drafts.Select(d => d.DraftNumber));
        foreach (var draft in twice)
        {
            var number = TakeFreeNumber(numbers, draft.DraftNumber);
            await db.DraftOrders
                .Where(d => d.Id == draft.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.DraftNumber, number), ct);
        }
    }

    /// <summary>
    /// A customer has one review of a product in a store. The older one stays, without its customer, as after a merge of two
    /// customers.
    /// </summary>
    private static Task<int> UnlinkSecondReviewsAsync(MerchelloDbContext db, Guid storeId, CancellationToken ct) =>
        db.ProductReviews
            .Where(r => r.StoreId == null &&
                        r.CustomerId != null &&
                        db.ProductReviews.Any(o => o.StoreId == storeId && o.ProductRootId == r.ProductRootId && o.CustomerId == r.CustomerId))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CustomerId, (Guid?)null), ct);

    private static Kind Of<T>(Expression<Func<T, bool>>? among = null) where T : class =>
        new(
            typeof(T),
            (db, storeId, ct) => WithStore(db.Set<T>(), null, among)
                .ExecuteUpdateAsync(s => s.SetProperty(r => EF.Property<Guid?>(r, nameof(Invoice.StoreId)), storeId), ct));

    /// <param name="key">What the database takes only once in a store.</param>
    /// <param name="among">The records that the unique index is for.</param>
    private static Kind Unique<T, TKey>(
        string name,
        Expression<Func<T, TKey>> key,
        Expression<Func<T, string>> title,
        Expression<Func<T, bool>>? among = null) where T : class =>
        Of<T>() with
        {
            FindDuplicatesAsync = async (db, storeId, ct) =>
            {
                var records = db.Set<T>().AsNoTracking();
                var titles = await WithStore(records, null, among)
                    .Join(WithStore(records, storeId, among), key, key, (record, _) => record)
                    .Select(title)
                    .Distinct()
                    .Take(MaxNamedDuplicates)
                    .ToListAsync(ct);
                return titles.Select(t => $"{name} \"{t}\"");
            }
        };

    private static IQueryable<T> WithStore<T>(IQueryable<T> records, Guid? storeId, Expression<Func<T, bool>>? among) where T : class
    {
        var ofStore = records.Where(r => EF.Property<Guid?>(r, nameof(Invoice.StoreId)) == storeId);
        return among == null ? ofStore : ofStore.Where(among);
    }

    private sealed record Kind(Type Type, Func<MerchelloDbContext, Guid, CancellationToken, Task> AssignAsync)
    {
        public Func<MerchelloDbContext, Guid, CancellationToken, Task<IEnumerable<string>>>? FindDuplicatesAsync { get; init; }
    }
}
