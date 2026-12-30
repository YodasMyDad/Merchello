using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.DataSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// Stock that checkout sells bundles from warns when it runs low, also when the product itself is not sold from that
/// warehouse. Default threshold: 5.
/// </summary>
[Collection("Integration Tests")]
public class LowStockBundleTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public LowStockBundleTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    public enum Kit { PartLinked, PartUnlinked, PartOfABundleInTheBundle, OnlyDigitalParts }

    [Theory]
    [InlineData(Kit.PartLinked)]
    [InlineData(Kit.PartUnlinked)]
    [InlineData(Kit.PartOfABundleInTheBundle)]
    [InlineData(Kit.OnlyDigitalParts)]
    public async Task StockThatAKitIsSoldFrom_Warns(Kit kind)
    {
        var data = _fixture.CreateDataBuilder();
        var main = data.CreateWarehouse("Main", "GB");
        var other = data.CreateWarehouse("Other", "GB");
        Product Add(string name, params Warehouse[] linked)
        {
            var root = data.CreateProductRoot(name);
            foreach (var warehouse in linked) data.AddWarehouseToProductRoot(root, warehouse);
            return data.CreateProduct(name, root, 10m);
        }

        var kit = Add("Kit", main);
        kit.IsBundle = true;
        kit.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        var part = Add("Part", main, other);
        part.ProductRoot.IsDigitalProduct = kind == Kit.OnlyDigitalParts;
        var watched = kind == Kit.OnlyDigitalParts ? kit : part;
        data.CreateProductWarehouse(watched, main, stock: 6);
        var holder = kit;
        if (kind == Kit.PartOfABundleInTheBundle)
        {
            holder = Add("Inner kit", other);
            holder.IsBundle = true;
            holder.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
            AddPart(kit, holder);
        }

        AddPart(holder, part);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        if (kind is Kit.PartUnlinked or Kit.PartOfABundleInTheBundle)
        {
            (await _fixture.GetService<IProductService>().UpdateProductRoot(part.ProductRootId,
                new UpdateProductRootDto { WarehouseIds = [other.Id] })).Success.ShouldBeTrue();
        }

        await using var db = _fixture.CreateDbContext();
        var loaded = await db.Products.AsNoTracking()
            .Include(p => p.ProductWarehouses)
            .Include(p => p.ProductRoot).ThenInclude(r => r.ProductRootWarehouses).ThenInclude(w => w.Warehouse)
            .SingleAsync(p => p.Id == kit.Id);
        async Task<WarehouseSelectionResult> Checkout(int quantity) => await _fixture.GetService<IWarehouseService>().SelectWarehouseForProduct(
            new SelectWarehouseForProductParameters { Product = loaded, ShippingAddress = new Address { CountryCode = "GB" }, Quantity = quantity });
        var six = await Checkout(6);
        six.Warehouse.ShouldNotBeNull().Id.ShouldBe(main.Id, "checkout sells the kit from this stock");
        (await Checkout(7)).Warehouse.ShouldBeNull("and from no more than this stock");

        var publisher = new RecordingNotificationPublisher(_fixture.GetService<IMerchelloNotificationPublisher>());
        var inventory = ActivatorUtilities.CreateInstance<InventoryService>(_fixture.ServiceProvider, publisher);
        (await inventory.ReserveStockAsync(kit.Id, main.Id, 5)).Success.ShouldBeTrue();
        (await inventory.AllocateStockAsync(kit.Id, main.Id, 5)).Success.ShouldBeTrue();
        (await db.ProductWarehouses.AsNoTracking().SingleAsync(pw => pw.ProductId == watched.Id)).Stock.ShouldBe(1, "the sale took it from this stock");

        var warned = publisher.Published.OfType<LowStockNotification>().Select(n => (n.ProductId, n.CurrentStock)).ToList();
        var listed = (await _fixture.GetService<IWarehouseService>().GetLowStockProducts()).Select(i => i.ProductId).ToList();
        (warned.Contains((watched.Id, 1)), listed.Contains(watched.Id)).ShouldBe((true, true), $"{kind}: (warned, listed)");
    }

    /// <summary>Checkout sells none of it, so its own stock record can stay low forever.</summary>
    [Fact]
    public async Task KitWithoutParts_DoesNotWarn()
    {
        var data = _fixture.CreateDataBuilder();
        var main = data.CreateWarehouse("Main", "GB");
        var root = data.CreateProductRoot("Kit");
        data.AddWarehouseToProductRoot(root, main);
        var kit = data.CreateProduct("Kit", root, 10m);
        kit.IsBundle = true;
        kit.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        data.CreateProductWarehouse(kit, main, stock: 1);
        await data.SaveChangesAsync();
        await using var db = _fixture.CreateDbContext();
        var loaded = await db.Products.AsNoTracking()
            .Include(p => p.ProductWarehouses)
            .Include(p => p.ProductRoot).ThenInclude(r => r.ProductRootWarehouses).ThenInclude(w => w.Warehouse)
            .SingleAsync(p => p.Id == kit.Id);

        (await _fixture.GetService<IWarehouseService>().SelectWarehouseForProduct(
            new SelectWarehouseForProductParameters { Product = loaded, ShippingAddress = new Address { CountryCode = "GB" }, Quantity = 1 }))
            .Warehouse.ShouldBeNull("checkout sells none of it");
        (await _fixture.GetService<IWarehouseService>().GetLowStockProducts()).ShouldBeEmpty();
        (await LowStockRule.IsWatchedAsync(db, kit.Id, main.Id, CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task List_NeedsNoMoreQueriesForMoreBundles()
    {
        var data = _fixture.CreateDataBuilder();
        var main = data.CreateWarehouse("Main", "GB");
        var other = data.CreateWarehouse("Other", "GB");
        async Task AddBundlesAsync(int from, int count)
        {
            for (var i = from; i < from + count; i++)
            {
                var partRoot = data.CreateProductRoot($"Part {i}");
                data.AddWarehouseToProductRoot(partRoot, other);
                var part = data.CreateProduct($"Part {i}", partRoot, 5m);
                data.CreateProductWarehouse(part, main, stock: 1);
                data.CreateProductWarehouse(part, other, stock: 50);
                var kitRoot = data.CreateProductRoot($"Kit {i}");
                data.AddWarehouseToProductRoot(kitRoot, main);
                var kit = data.CreateProduct($"Kit {i}", kitRoot, 10m);
                kit.IsBundle = true;
                kit.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
                AddPart(kit, part);
            }

            await data.SaveChangesAsync();
        }

        async Task<(int Items, int Queries)> ListAsync()
        {
            using var counter = new QueryCounter();
            var items = await _fixture.GetService<IWarehouseService>().GetLowStockProducts();
            return (items.Count, counter.Count);
        }

        await AddBundlesAsync(0, 1);
        await ListAsync();
        var one = await ListAsync();
        await AddBundlesAsync(1, 30);
        var many = await ListAsync();

        one.Items.ShouldBe(1);
        many.Items.ShouldBe(31);
        many.Queries.ShouldBe(one.Queries);
    }

    private void AddPart(Product bundle, Product part) =>
        _fixture.DbContext.ProductBundleComponents.Add(new ProductBundleComponent
        {
            BundleProductId = bundle.Id,
            ComponentProductId = part.Id,
            Quantity = 1
        });
}
