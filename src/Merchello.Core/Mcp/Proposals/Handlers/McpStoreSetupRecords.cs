using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Proposals.Handlers;

/// <summary>
/// The records that store setup can create. The setup saves them one after the other and does not say how far it got,
/// so they are compared before and after a setup that stopped.
/// </summary>
internal static class McpStoreSetupRecords
{
    private const string ProductTypePrefix = "product type ";

    /// <summary>
    /// Every record by id, with a name that reads well in "These changes were saved: ...".
    /// </summary>
    public static async Task<Dictionary<Guid, string>> ReadAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
        CancellationToken ct)
    {
        using var scope = scopeProvider.CreateScope();
        var records = await scope.ExecuteWithContextAsync(async db =>
        {
            var taxGroups = await db.TaxGroups.AsNoTracking().Select(g => new { g.Id, g.Name }).ToListAsync(ct);
            var types = await db.ProductTypes.AsNoTracking().Select(t => new { t.Id, t.Name }).ToListAsync(ct);
            var suppliers = await db.Suppliers.AsNoTracking().Select(s => new { s.Id, s.Name }).ToListAsync(ct);
            var warehouses = await db.Warehouses.AsNoTracking().Select(w => new { w.Id, w.Name }).ToListAsync(ct);
            var options = await db.ShippingOptions.AsNoTracking().Select(o => new { o.Id, o.Name }).ToListAsync(ct);
            return taxGroups.Select(g => (g.Id, Name: TaxGroup(g.Name)))
                .Concat(types.Select(t => (t.Id, Name: ProductType(t.Name))))
                .Concat(suppliers.Select(s => (s.Id, Name: Supplier(s.Name))))
                .Concat(warehouses.Select(w => (w.Id, Name: Warehouse(w.Name))))
                .Concat(options.Select(o => (o.Id, Name: ShippingOption(o.Name))))
                .ToDictionary(r => r.Id, r => r.Name);
        });
        scope.Complete();
        return records;
    }

    public static string TaxGroup(string? name) => $"tax group {McpProposalText.Quote(name)}";

    public static string ProductType(string? name) => $"{ProductTypePrefix}{McpProposalText.Quote(name)}";

    public static bool IsProductType(string record) => record.StartsWith(ProductTypePrefix, StringComparison.Ordinal);

    public static string Supplier(string? name) => $"supplier {McpProposalText.Quote(name)}";

    public static string Warehouse(string? name) => $"warehouse {McpProposalText.Quote(name)}";

    public static string ShippingOption(string? name) => $"shipping option {McpProposalText.Quote(name)}";
}
