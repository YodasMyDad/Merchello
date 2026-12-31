using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Payments.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Changes the <see cref="UnfinishedWork"/> marks of invoices. A change is only saved when the invoice's data is still as
/// it was read, so of two servers one gets it.
/// </summary>
internal static class UnfinishedWorkStore
{
    private const int MaxAttempts = 5;

    /// <summary>
    /// Whether the invoice was cancelled, refunded or changed by staff since the work started. It is then left alone.
    /// </summary>
    /// <param name="ignoresRefunds">For work that has its own rule for refunds.</param>
    /// <param name="ignoresEarlierRefunds">For the work after one payment, which can follow a refund of another one.</param>
    public static async Task<bool> IsLeftAloneAsync(
        MerchelloDbContext db,
        Invoice invoice,
        DateTime sinceUtc,
        CancellationToken ct,
        bool ignoresRefunds = false,
        bool ignoresEarlierRefunds = false) =>
        invoice.IsCancelled ||
        invoice.IsDeleted ||
        // A shopper who takes an offer after paying is the author of a note as well
        invoice.Notes.Any(n => n.DateCreated >= sinceUtc && n.AuthorId is { } author && author != Guid.Empty && author != invoice.CustomerId) ||
        (!ignoresRefunds && await db.Payments.AnyAsync(
            p => p.InvoiceId == invoice.Id &&
                 (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund) &&
                 (!ignoresEarlierRefunds || p.DateCreated >= sinceUtc),
            ct)) ||
        await db.Orders.AnyAsync(o => o.InvoiceId == invoice.Id && o.Status == OrderStatus.Cancelled, ct) ||
        await db.Customers.AnyAsync(c => c.Id == invoice.CustomerId && c.IsAnonymized, ct);

    /// <summary>
    /// Takes over the work that <paramref name="seen"/> says is unfinished. Returns the new mark, or null when another
    /// server was first or it is finished.
    /// </summary>
    public static async Task<UnfinishedWork?> TryTakeOverAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopes,
        Guid invoiceId,
        string key,
        UnfinishedWork seen,
        CancellationToken ct)
    {
        var mine = seen.Repeat(DateTime.UtcNow);
        using var scope = scopes.CreateScope();
        var isMine = await scope.ExecuteWriteWithContextAsync(db => TryChangeAsync(db, invoiceId, key, seen, mine, ct));
        scope.Complete();
        return isMine ? mine : null;
    }

    /// <summary>
    /// Removes the mark, or only the mark <paramref name="seen"/>. When that fails the work is repeated later, without what
    /// is known to be done.
    /// </summary>
    public static async Task FinishAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopes,
        Guid invoiceId,
        string key,
        ILogger logger,
        UnfinishedWork? seen = null)
    {
        try
        {
            await TransientDatabaseRetry.ExecuteAsync(
                async () =>
                {
                    using var scope = scopes.CreateScope();
                    await scope.ExecuteWriteWithContextAsync(db => TryChangeAsync(db, invoiceId, key, seen, next: null, CancellationToken.None));
                    scope.Complete();
                },
                logger,
                $"Saving that the work after the payment of invoice {invoiceId} is done",
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not save that the work after the payment of invoice {InvoiceId} is done.", invoiceId);
        }
    }

    /// <summary>
    /// Removes a single comma-delimited entry from <see cref="UnfinishedWork.Detail"/>, removing the mark altogether
    /// when no entries remain. Leaves other concurrently recorded entries intact.
    /// </summary>
    public static async Task FinishEntryAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopes,
        Guid invoiceId,
        string key,
        string entry,
        ILogger logger)
    {
        try
        {
            await TransientDatabaseRetry.ExecuteAsync(
                async () =>
                {
                    using var scope = scopes.CreateScope();
                    await scope.ExecuteWriteWithContextAsync(db => TryRemoveEntryAsync(db, invoiceId, key, entry, CancellationToken.None));
                    scope.Complete();
                },
                logger,
                $"Saving that follow-up entry {entry} of invoice {invoiceId} is done",
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not save that follow-up entry {Entry} of invoice {InvoiceId} is done.", entry, invoiceId);
        }
    }

    private static async Task<bool> TryRemoveEntryAsync(
        MerchelloDbContext db,
        Guid invoiceId,
        string key,
        string entry,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var before = await db.Invoices
                .AsNoTracking()
                .Where(i => i.Id == invoiceId)
                .Select(i => i.ExtendedData)
                .FirstOrDefaultAsync(ct);
            if (before == null || UnfinishedWork.Get(before, key) is not { } current)
            {
                return false;
            }

            var remaining = current.GetEntries();
            remaining.RemoveAll(item => item == entry);

            var after = new Dictionary<string, object>(before);
            if (remaining.Count == 0)
            {
                after.Remove(key);
            }
            else
            {
                var updated = current with { Detail = string.Join(',', remaining) };
                if (updated == current)
                {
                    return false;
                }

                updated.Set(after, key);
            }

            if (await db.Invoices
                    .Where(i => i.Id == invoiceId && i.ExtendedData == before)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(i => i.ExtendedData, after)
                            .SetProperty(i => i.DateUpdated, DateTime.UtcNow),
                        ct) == 1)
            {
                return true;
            }
        }

        throw new InvalidOperationException($"The data of invoice {invoiceId} kept changing.");
    }

    /// <summary>Removes the mark although the work is not done, and tells staff on the invoice.</summary>
    /// <returns>False when another server was first.</returns>
    public static async Task<bool> StopAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopes,
        Guid invoiceId,
        string key,
        UnfinishedWork seen,
        string staffNote,
        CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var isStopped = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            if (!await TryChangeAsync(db, invoiceId, key, seen, next: null, ct))
            {
                return false;
            }

            var invoice = await db.Invoices.FirstAsync(i => i.Id == invoiceId, ct);
            invoice.Notes.Add(new InvoiceNote
            {
                DateCreated = DateTime.UtcNow,
                Author = "System",
                Description = staffNote,
                VisibleToCustomer = false
            });
            invoice.DateUpdated = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();
        return isStopped;
    }

    private static async Task<bool> TryChangeAsync(
        MerchelloDbContext db,
        Guid invoiceId,
        string key,
        UnfinishedWork? seen,
        UnfinishedWork? next,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var before = await db.Invoices
                .AsNoTracking()
                .Where(i => i.Id == invoiceId)
                .Select(i => i.ExtendedData)
                .FirstOrDefaultAsync(ct);
            if (before == null || !before.ContainsKey(key) || (seen != null && UnfinishedWork.Get(before, key) != seen))
            {
                return false;
            }

            var after = new Dictionary<string, object>(before);
            if (next == null)
            {
                after.Remove(key);
            }
            else
            {
                next.Set(after, key);
            }

            if (await db.Invoices
                    .Where(i => i.Id == invoiceId && i.ExtendedData == before)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(i => i.ExtendedData, after)
                            .SetProperty(i => i.DateUpdated, DateTime.UtcNow),
                        ct) == 1)
            {
                return true;
            }
        }

        throw new InvalidOperationException($"The data of invoice {invoiceId} kept changing.");
    }
}
