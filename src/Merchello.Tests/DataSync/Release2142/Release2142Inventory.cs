using System.Globalization;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Tests.DataSync.Release2142;

/// <summary>
/// The stock file of release 2.14.2.
/// </summary>
internal static class Release2142Inventory
{
    private static readonly string[] Headers = ["Handle", "Title", "SKU", "HS Code", "Location", "Available", "On hand", "Committed"];

    public static async Task<string> ExportAsync(ServiceTestFixture fixture)
    {
        await using var db = fixture.CreateDbContext();
        var stock = await db.ProductWarehouses
            .AsNoTracking()
            .Include(pw => pw.Product).ThenInclude(p => p.ProductRoot)
            .Include(pw => pw.Warehouse)
            .OrderBy(pw => pw.ProductId)
            .ThenBy(pw => pw.WarehouseId)
            .ToListAsync();
        return Release2142Csv.Write(Headers, stock.Select(pw => new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Handle"] = pw.Product.ProductRoot.RootUrl ?? pw.Product.ProductRoot.RootName,
            ["Title"] = pw.Product.ProductRoot.RootName,
            ["SKU"] = pw.Product.Sku,
            ["HS Code"] = pw.Product.HsCode,
            ["Location"] = pw.Warehouse.Name,
            ["Available"] = Math.Max(0, pw.Stock - pw.ReservedStock).ToString(CultureInfo.InvariantCulture),
            ["On hand"] = pw.Stock.ToString(CultureInfo.InvariantCulture),
            ["Committed"] = pw.ReservedStock.ToString(CultureInfo.InvariantCulture)
        }));
    }
}
