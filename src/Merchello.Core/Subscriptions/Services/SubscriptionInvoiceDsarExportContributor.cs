using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Subscriptions.Services;

/// <summary>
/// Contributes linked subscription renewal invoice history to GDPR Art. 15/20 DSAR exports (P5.1).
/// </summary>
public class SubscriptionInvoiceDsarExportContributor(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider) : IDsarExportContributor
{
    public string SectionKey => "subscriptionInvoices";

    public async Task<object?> CollectAsync(Guid customerId, string customerEmail, CancellationToken ct = default)
    {
        if (customerId == Guid.Empty) return null;

        using var scope = efCoreScopeProvider.CreateScope();
        var rows = await scope.ExecuteWithContextAsync(async db =>
            await db.SubscriptionInvoices
                .AsNoTracking()
                .Include(si => si.Subscription)
                .Include(si => si.Invoice)
                .Where(si => si.Subscription != null && si.Subscription.CustomerId == customerId)
                .OrderByDescending(si => si.DateCreated)
                .ToListAsync(ct));
        scope.Complete();

        if (rows.Count == 0)
        {
            return null;
        }

        return rows.Select(si => new
        {
            si.Id,
            si.SubscriptionId,
            si.InvoiceId,
            InvoiceNumber = si.Invoice?.InvoiceNumber,
            si.PeriodStart,
            si.PeriodEnd,
            si.DateCreated
        }).ToList();
    }
}
