using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// Tells staff on the invoice what happened to its gift cards. The customer never sees these notes.
/// </summary>
internal static class GiftCardStaffNotes
{
    /// <summary>
    /// Adds notes to the invoice.
    /// </summary>
    /// <param name="efCoreScopeProvider">Gives the write scope. Do not call this inside another one.</param>
    /// <param name="logger">Logs a retry.</param>
    /// <param name="invoiceId">The invoice.</param>
    /// <param name="descriptions">The texts, without a full gift card code.</param>
    /// <param name="onlyOnce">Leaves out a text the invoice already has, for a check that runs again and again.</param>
    public static async Task AddAsync(
        IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
        ILogger logger,
        Guid invoiceId,
        IReadOnlyCollection<string> descriptions,
        bool onlyOnce)
    {
        if (descriptions.Count == 0)
        {
            return;
        }

        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                await DeadlockPriority.YieldToOthersAsync(db, CancellationToken.None);
                await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, CancellationToken.None);
                var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId);
                var added = descriptions
                    .Distinct()
                    .Where(description => !onlyOnce || invoice?.Notes.Any(n => n.Description == description) == false)
                    .ToList();
                if (invoice == null || added.Count == 0)
                {
                    return false;
                }

                var nowUtc = DateTime.UtcNow;
                invoice.Notes.AddRange(added.Select(description => new InvoiceNote
                {
                    DateCreated = nowUtc,
                    Author = "System",
                    VisibleToCustomer = false,
                    Description = description
                }));
                invoice.DateUpdated = nowUtc;
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }, logger, "Adding a gift card note", CancellationToken.None);
    }
}
