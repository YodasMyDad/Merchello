using System.Text.Json.Nodes;
using Merchello.Core.Data;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// Finds the records that the identifiers in a proposal point at: what they are, and a readable name, so a reviewer
/// sees "Main warehouse" next to the ID. Records outside the active store are left out, as if they did not exist.
/// </summary>
internal sealed class McpProposalRecordFinder(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IStoreContext? storeContext,
    IMerchelloMultiStoreService? multiStoreService,
    IEntityService? entityService)
{
    private const int BatchSize = 500;

    public async Task<IReadOnlyDictionary<Guid, McpProposalRecord>> FindAsync(
        IEnumerable<JsonNode?> values,
        CancellationToken ct = default)
    {
        var ids = new HashSet<Guid>();
        foreach (var value in values)
        {
            Collect(value, ids);
        }

        var records = new Dictionary<Guid, McpProposalRecord>();
        if (ids.Count == 0)
        {
            return records;
        }

        var allowedRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync<bool>(async db =>
        {
            foreach (var chunk in ids.Chunk(BatchSize))
            {
                var batch = chunk.ToList();
                var products = await db.Products.AsNoTracking()
                    .Where(p => batch.Contains(p.Id))
                    .Select(p => new { p.Id, p.ProductRootId, p.Name, p.Sku })
                    .ToListAsync(ct);
                Add(McpProposalRecordKind.Variant, products
                    .Where(p => allowedRootIds == null || allowedRootIds.Contains(p.ProductRootId))
                    .Select(p => (p.Id, string.IsNullOrWhiteSpace(p.Sku) ? p.Name : $"{p.Name}, SKU {p.Sku}")));

                var roots = await db.RootProducts.AsNoTracking()
                    .Where(r => batch.Contains(r.Id))
                    .Select(r => new { r.Id, r.RootName })
                    .ToListAsync(ct);
                Add(McpProposalRecordKind.Product, roots
                    .Where(r => allowedRootIds == null || allowedRootIds.Contains(r.Id))
                    .Select(r => (r.Id, r.RootName)));

                var warehouses = await db.Warehouses.AsNoTracking()
                    .Where(w => batch.Contains(w.Id))
                    .Select(w => new { w.Id, w.Name })
                    .ToListAsync(ct);
                Add(McpProposalRecordKind.Warehouse, warehouses
                    .Where(w => allowedWarehouseIds == null || allowedWarehouseIds.Contains(w.Id))
                    .Select(w => (w.Id, w.Name)));

                var shippingOptions = await db.ShippingOptions.AsNoTracking()
                    .Where(o => batch.Contains(o.Id))
                    .Select(o => new { o.Id, o.WarehouseId, o.Name })
                    .ToListAsync(ct);
                Add(McpProposalRecordKind.ShippingOption, shippingOptions
                    .Where(o => allowedWarehouseIds == null || allowedWarehouseIds.Contains(o.WarehouseId))
                    .Select(o => (o.Id, o.Name)));

                var markets = await db.Markets.AsNoTracking()
                    .ApplyStoreScope(storeContext, m => m.StoreId)
                    .Where(m => batch.Contains(m.Id))
                    .Select(m => new { m.Id, m.Name })
                    .ToListAsync(ct);
                Add(McpProposalRecordKind.Market, markets.Select(m => (m.Id, (string?)m.Name)));

                await AddAllAsync(McpProposalRecordKind.Collection, db.ProductCollections.Where(x => batch.Contains(x.Id)).Select(x => new NamedId(x.Id, x.Name)));
                await AddAllAsync(McpProposalRecordKind.ProductType, db.ProductTypes.Where(x => batch.Contains(x.Id)).Select(x => new NamedId(x.Id, x.Name)));
                await AddAllAsync(McpProposalRecordKind.FilterGroup, db.ProductFilterGroups.Where(x => batch.Contains(x.Id)).Select(x => new NamedId(x.Id, x.Name)));
                await AddAllAsync(McpProposalRecordKind.Filter, db.ProductFilters.Where(x => batch.Contains(x.Id)).Select(x => new NamedId(x.Id, x.Name)));
                await AddAllAsync(McpProposalRecordKind.TaxGroup, db.TaxGroups.Where(x => batch.Contains(x.Id)).Select(x => new NamedId(x.Id, x.Name)));
                await AddAllAsync(McpProposalRecordKind.Supplier, db.Suppliers.Where(x => batch.Contains(x.Id)).Select(x => new NamedId(x.Id, x.Name)));
                await AddAllAsync(McpProposalRecordKind.CustomerSegment, db.CustomerSegments.Where(x => batch.Contains(x.Id)).Select(x => new NamedId(x.Id, x.Name)));
                await AddAllAsync(McpProposalRecordKind.Customer, db.Customers.Where(x => batch.Contains(x.Id)).Select(x => new NamedId(x.Id, x.Email)));
                await AddAllAsync(McpProposalRecordKind.Store, db.MerchelloStores.Where(x => batch.Contains(x.Id)).Select(x => new NamedId(x.Id, x.DisplayName)));
                await AddAllAsync(McpProposalRecordKind.Invoice, db.Invoices
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .Where(x => batch.Contains(x.Id))
                    .Select(x => new NamedId(x.Id, x.InvoiceNumber)));
                await AddAllAsync(McpProposalRecordKind.Order, db.Orders
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .Where(x => batch.Contains(x.Id))
                    .Select(x => new NamedId(x.Id, null)));
            }

            return true;
        });
        scope.Complete();
        AddUmbracoRecords(ids, records);
        return records;

        async Task AddAllAsync(McpProposalRecordKind kind, IQueryable<NamedId> query) =>
            Add(kind, (await query.ToListAsync(ct)).Select(x => (x.Id, x.Name)));

        void Add(McpProposalRecordKind kind, IEnumerable<(Guid Id, string? Name)> found)
        {
            foreach (var (id, name) in found)
            {
                records.TryAdd(id, new McpProposalRecord(kind, name));
            }
        }
    }

    private void AddUmbracoRecords(HashSet<Guid> ids, Dictionary<Guid, McpProposalRecord> records)
    {
        if (entityService == null)
        {
            return;
        }

        foreach (var id in ids.Where(id => id != Guid.Empty && !records.ContainsKey(id)))
        {
            if (entityService.Get(id, UmbracoObjectTypes.MemberGroup) is { } group)
            {
                records[id] = new McpProposalRecord(McpProposalRecordKind.MemberGroup, group.Name);
            }
            else if (entityService.Get(id, UmbracoObjectTypes.Media) is { } media)
            {
                records[id] = new McpProposalRecord(McpProposalRecordKind.Media, media.Name);
            }
        }
    }

    private static void Collect(JsonNode? node, HashSet<Guid> ids)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (_, child) in obj)
                {
                    Collect(child, ids);
                }
                break;
            case JsonArray array:
                foreach (var child in array)
                {
                    Collect(child, ids);
                }
                break;
            case JsonValue value when Guid.TryParseExact(value.ToString(), "D", out var id):
                ids.Add(id);
                break;
        }
    }

    private sealed record NamedId(Guid Id, string? Name);
}
