using System.Collections.Concurrent;
using System.Text;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

[Collection("Integration Tests")]
public class ConcurrentSaleImportTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ConcurrentSaleImportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData("On hand", "OnHand", false)]
    [InlineData("Available", "Available", false)]
    [InlineData("Variant Inventory Qty", "VariantInventoryQty", true)]
    public async Task SalesInParallelWithTheImport_AreAllCounted(string column, string field, bool isProductFile)
    {
        const int count = 60;
        var ids = await SeedAsync(count);
        var csv = new StringBuilder(isProductFile ? $"Handle,Variant SKU,{column}\n" : $"Handle,SKU,{column}\n");
        for (var i = 0; i < count; i++)
        {
            csv.Append($"sale-{i},SALE-{i},1100\n");
        }

        var processor = _fixture.GetService<IEnumerable<IDataSyncEntityProcessor>>()
            .Single(p => p.EntityType == (isProductFile ? DataSyncEntityType.Products : DataSyncEntityType.Inventory));
        var sold = new ConcurrentDictionary<Guid, int>();
        using var stop = new CancellationTokenSource();
        Task? sales = null;
        await processor.ImportAsync(new DataSyncProcessingContext
        {
            Run = new DataSyncRun { Id = Guid.NewGuid() },
            Document = new DataSyncCsvEngine().ParseAndInspectBytes(Encoding.UTF8.GetBytes(csv.ToString())),
            Options = new DataSyncImportOptionsDto(),
            TargetToSourceMap = new Dictionary<string, string>
            {
                ["Handle"] = "Handle",
                [isProductFile ? "VariantSku" : "Sku"] = isProductFile ? "Variant SKU" : "SKU",
                [field] = column
            },
            // The import has read the stock now, and has written the first rows but not the last one
            ReportProgressAsync = async (_, _) =>
            {
                if (sales == null)
                {
                    using (ExecutionContext.SuppressFlow())
                    {
                        sales = Task.Run(() => SellAsync(ids, sold, stop.Token));
                    }

                    // On a busy machine the import could finish before the first sale, so it waits for a sale of the last product
                    for (var wait = 0; !sold.ContainsKey(ids[^1]) && !sales.IsCompleted; wait++)
                    {
                        wait.ShouldBeLessThan(6000, "no sale went through in a minute");
                        await Task.Delay(10, CancellationToken.None);
                    }
                }
            }
        });
        await stop.CancelAsync();
        await sales!;

        await using var db = _fixture.CreateDbContext();
        var stocks = await db.ProductWarehouses.AsNoTracking().ToDictionaryAsync(p => p.ProductId, p => p.Stock);
        sold.ShouldContainKey(ids[^1]);
        ids.Where(id => stocks[id] != 1100 - sold.GetValueOrDefault(id))
            .Select(id => $"{stocks[id]} instead of {1100 - sold.GetValueOrDefault(id)}")
            .ShouldBeEmpty();
    }

    private async Task SellAsync(List<Guid> ids, ConcurrentDictionary<Guid, int> sold, CancellationToken ct)
    {
        var random = new Random(7);
        while (!ct.IsCancellationRequested)
        {
            var id = sold.ContainsKey(ids[^1]) ? ids[random.Next(ids.Count)] : ids[^1];
            try
            {
                await using var db = _fixture.CreateDbContext();
                // As the inventory service does: a tracked change, guarded by the concurrency token
                (await db.ProductWarehouses.SingleAsync(p => p.ProductId == id, CancellationToken.None)).Stock -= 1;
                await db.SaveChangesAsync(CancellationToken.None);
                sold.AddOrUpdate(id, 1, (_, n) => n + 1);
            }
            catch (Exception ex) when (ex is DbUpdateException or System.Data.Common.DbException)
            {
                // Busy: that sale did not happen
            }

            await Task.Delay(1, CancellationToken.None);
        }
    }

    private async Task<List<Guid>> SeedAsync(int count)
    {
        var builder = _fixture.CreateDataBuilder();
        var main = builder.CreateWarehouse("Main");
        var taxGroup = builder.CreateTaxGroup();
        var type = builder.CreateProductType();
        List<Guid> ids = [];
        for (var i = 0; i < count; i++)
        {
            var root = builder.CreateProductRoot($"Sale {i}", taxGroup, type);
            root.RootUrl = $"sale-{i}";
            var product = builder.CreateProduct($"Sale {i}", root, 10m);
            product.Sku = $"SALE-{i}";
            builder.AddWarehouseToProductRoot(root, main, 1);
            builder.CreateProductWarehouse(product, main, stock: 1000);
            ids.Add(product.Id);
        }

        await builder.SaveChangesAsync();
        return ids;
    }
}
