using Merchello.Core.Data;
using Merchello.Core.Returns.Factories;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.uSync.Services;

/// <summary>
/// Finds out whether anybody has set up or used Merchello on this site. uSync's first boot is the first start with uSync,
/// not with an empty database, so it also happens when uSync is added to a site that has been running for years.
/// </summary>
public class MerchelloUSyncSetupDetector(IEFCoreScopeProvider<MerchelloDbContext> scopeProvider)
{
    /// <summary>
    /// Returns true when the site has a store, configuration that an import could overwrite, or commerce data. The last one
    /// finds shops that only have their settings in appsettings.json.
    /// </summary>
    public async Task<bool> IsSetUpAsync(CancellationToken ct = default)
    {
        using var scope = scopeProvider.CreateScope();
        var isSetUp = await scope.ExecuteWithContextAsync(async db =>
            await db.MerchelloStores.AnyAsync(ct) ||
            await db.TaxGroups.AnyAsync(ct) ||
            await db.Markets.AnyAsync(ct) ||
            await db.CustomOrderStatuses.AnyAsync(ct) ||
            await db.DocumentTemplates.AnyAsync(ct) ||
            await db.EmailConfigurations.AnyAsync(ct) ||
            await db.Warehouses.AnyAsync(ct) ||
            await db.RootProducts.AnyAsync(ct) ||
            await db.Invoices.AnyAsync(ct) ||
            await HasOwnReturnReasonsAsync(db, ct));
        scope.Complete();
        return isSetUp;
    }

    /// <summary>Merchello adds its default return reasons to every new site before uSync's files are imported.</summary>
    private static async Task<bool> HasOwnReturnReasonsAsync(MerchelloDbContext db, CancellationToken ct)
    {
        var reasons = await db.ReturnReasons
            .AsNoTracking()
            .Select(x => new { x.Name, x.Description, x.RequiresCustomerComment, x.IsActive, x.SortOrder })
            .ToListAsync(ct);
        if (reasons.Count == 0)
        {
            return false;
        }

        var defaults = new ReturnFactory().CreateDefaultReturnReasons()
            .Select(x => new { x.Name, x.Description, x.RequiresCustomerComment, x.IsActive, x.SortOrder })
            .ToHashSet();
        return !defaults.SetEquals(reasons);
    }
}
