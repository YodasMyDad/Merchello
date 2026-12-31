using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Returns;

/// <summary>
/// A return puts stock back with the same rules as <see cref="IInventoryService.ReverseAllocationAsync"/>.
/// </summary>
[Collection("Integration Tests")]
public class ReturnRestockRulesTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ReturnRestockRulesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData("tracked")]
    [InlineData("untracked")]
    [InlineData("digital")]
    [InlineData("missing")]
    [InlineData("bundle")]
    [InlineData("bundle with an untracked part")]
    [InlineData("bundle with a missing part")]
    public async Task ReverseAllocationInScope_DoesTheSameAsReverseAllocation(string kind)
    {
        var expected = await RunAsync(kind, async (productId, warehouseId) =>
        {
            var publisher = new RecordingNotificationPublisher(_fixture.GetService<Merchello.Core.Notifications.Interfaces.IMerchelloNotificationPublisher>());
            var inventory = ActivatorUtilities.CreateInstance<InventoryService>(_fixture.GetService<IServiceProvider>(), publisher);
            var result = await inventory.ReverseAllocationAsync(productId, warehouseId, 2);
            return (result.Success, publisher.Published.OfType<StockAdjustedNotification>().ToList());
        });

        var actual = await RunAsync(kind, async (productId, warehouseId) =>
        {
            using var scope = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
            var adjustments = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var result = await InventoryService.ReverseAllocationInScopeAsync(
                    db, new InventoryMovementFactory(), productId, warehouseId, 2, CancellationToken.None);
                await db.SaveChangesAsync();
                return result;
            });
            scope.Complete();
            return (adjustments != null, adjustments?.ToList() ?? []);
        });

        actual.ShouldBe(expected);
        if (kind == "bundle")
        {
            expected.ShouldContain("stock Part 1: 7 ");
            expected.ShouldContain("stock Part 2: 13 ");
            expected.ShouldContain("stock Main: 5 ");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestockItems_OfABundle_DoesTheSameAsReverseAllocation(bool withUntrackedPart)
    {
        List<string> results = [];
        foreach (var useReturn in new[] { false, true })
        {
            _fixture.ResetDatabase();
            var scenario = await new ReturnScenario(_fixture).ReceiveAsync(60m, [("manual", 60m)], quantities: [2]);
            var data = _fixture.CreateDataBuilder();
            var bundleId = scenario.Products[0].Id;
            var parts = new[] { data.CreateProduct("Part 1"), data.CreateProduct("Part 2") };
            var warehouse = await _fixture.DbContext.Warehouses.SingleAsync(w => w.Id == scenario.Warehouse.Id);
            data.CreateProductWarehouse(parts[0], warehouse, stock: 5);
            data.CreateProductWarehouse(parts[1], warehouse, stock: 7).TrackStock = !withUntrackedPart;
            await data.SaveChangesAsync();
            var bundle = await _fixture.DbContext.Products.SingleAsync(p => p.Id == bundleId);
            bundle.IsBundle = true;
            bundle.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
            _fixture.DbContext.ProductBundleComponents.AddRange(
                new ProductBundleComponent { BundleProductId = bundleId, ComponentProductId = parts[0].Id, Quantity = 1 },
                new ProductBundleComponent { BundleProductId = bundleId, ComponentProductId = parts[1].Id, Quantity = 3 });
            await _fixture.DbContext.SaveChangesAsync();
            _fixture.DbContext.ChangeTracker.Clear();

            var ok = useReturn
                ? (await scenario.Returns.RestockItemsAsync(new RestockReturnItemsParameters { ReturnId = scenario.ReturnId })).Success
                : (await _fixture.GetService<IInventoryService>().ReverseAllocationAsync(bundleId, scenario.Warehouse.Id, 2)).Success;

            var names = new Dictionary<Guid, string> { [bundleId] = "bundle", [parts[0].Id] = "p1", [parts[1].Id] = "p2" };
            _fixture.DbContext.ChangeTracker.Clear();
            var stock = (await _fixture.DbContext.ProductWarehouses.AsNoTracking().ToListAsync()).Select(s => $"{names[s.ProductId]}={s.Stock}/{s.ReservedStock}").Order();
            var moves = (await _fixture.DbContext.InventoryMovements.AsNoTracking().ToListAsync())
                .Select(m => $"{names[m.ProductId]}:{m.MovementType}:{m.StockBefore}>{m.StockAfter}:{m.Reason!.Replace(bundleId.ToString(), "id")}:{m.ReferenceId == bundleId}:{m.ReferenceType}").Order();
            results.Add($"{ok}|{string.Join(",", stock)}|{string.Join(",", moves)}");
        }

        results[1].ShouldBe(results[0]);
        results[0].ShouldContain("p1=7");
        results[0].ShouldContain("bundle=10");
    }

    private async Task<string> RunAsync(string kind, Func<Guid, Guid, Task<(bool Success, List<StockAdjustedNotification> Adjustments)>> reverse)
    {
        _fixture.ResetDatabase();
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse();
        var product = data.CreateProduct("Main");
        var parts = new List<Product> { data.CreateProduct("Part 1"), data.CreateProduct("Part 2") };
        if (kind != "missing")
        {
            data.CreateProductWarehouse(product, warehouse, stock: 5).TrackStock = kind != "untracked";
        }

        product.ProductRoot.IsDigitalProduct = kind == "digital";
        data.CreateProductWarehouse(parts[0], warehouse, stock: 5);
        if (kind != "bundle with a missing part")
        {
            data.CreateProductWarehouse(parts[1], warehouse, stock: 7).TrackStock = kind != "bundle with an untracked part";
        }

        if (kind.StartsWith("bundle", StringComparison.Ordinal))
        {
            product.IsBundle = true;
            product.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
            _fixture.DbContext.ProductBundleComponents.AddRange(
                new ProductBundleComponent { BundleProductId = product.Id, ComponentProductId = parts[0].Id, Quantity = 1 },
                new ProductBundleComponent { BundleProductId = product.Id, ComponentProductId = parts[1].Id, Quantity = 3 });
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var names = parts.Append(product).ToDictionary(p => p.Id, p => p.Name);

        var (success, adjustments) = await reverse(product.Id, warehouse.Id);

        _fixture.DbContext.ChangeTracker.Clear();
        var stock = await _fixture.DbContext.ProductWarehouses.AsNoTracking().ToListAsync();
        var movements = await _fixture.DbContext.InventoryMovements.AsNoTracking().ToListAsync();
        return string.Join(Environment.NewLine,
        [
            $"success: {success}",
            .. stock.Select(s => $"stock {names[s.ProductId]}: {s.Stock} ({s.ReservedStock})").Order(),
            .. movements.Select(m => $"movement {names[m.ProductId]}: {m.MovementType} {m.StockBefore}>{m.StockAfter} {m.ReservedBefore}>{m.ReservedAfter} {m.Reason?.Replace(product.Id.ToString(), "id")} {m.ReferenceId == product.Id} {m.ReferenceType} {m.ActorName}").Order(),
            .. adjustments.Select(a => $"notification {names[a.ProductId]}: {a.PreviousStock}>{a.NewStock} {a.Reason}").Order()
        ]);
    }
}
