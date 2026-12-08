using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DraftOrders.Services;

/// <summary>
/// Contributes customer draft orders / quotes to GDPR Art. 15/20 DSAR exports.
/// </summary>
public class DraftOrderDsarExportContributor(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider) : IDsarExportContributor
{
    public string SectionKey => "draftOrders";

    public async Task<object?> CollectAsync(Guid customerId, string customerEmail, CancellationToken ct = default)
    {
        var normalizedEmail = customerEmail.Trim().ToLowerInvariant();
        using var scope = efCoreScopeProvider.CreateScope();
        var drafts = await scope.ExecuteWithContextAsync(async db =>
            await db.DraftOrders
                .AsNoTracking()
                .Include(d => d.LineItems)
                .AsSplitQuery()
                .Where(d =>
                    d.CustomerId == customerId ||
                    (d.CustomerEmail != null && d.CustomerEmail.ToLower() == normalizedEmail))
                .OrderByDescending(d => d.DateCreated)
                .ToListAsync(ct));
        scope.Complete();

        if (drafts.Count == 0)
        {
            return null;
        }

        return drafts.Select(d => new
        {
            id = d.Id,
            draftNumber = d.DraftNumber,
            status = d.Status.ToString(),
            customerEmail = d.CustomerEmail,
            currencyCode = d.CurrencyCode,
            subTotal = d.SubTotal,
            tax = d.Tax,
            total = d.Total,
            dateCreated = d.DateCreated,
            lineItems = d.LineItems.Select(li => new { li.Name, li.Sku, li.Quantity, li.UnitPrice }).ToList()
        }).ToList();
    }
}
