using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Resources;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// Low stock lists, counts and e-mails only name stock that the shop sells from, as the product page does. Default
/// threshold: 5.
/// </summary>
[Collection("Integration Tests")]
public class LowStockAlertTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public LowStockAlertTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task ListsAndCounts_NameOnlyStockTheShopSellsFrom()
    {
        var (mug, main, old) = await SeedAsync();
        var warehouses = _fixture.GetService<IWarehouseService>();

        (await warehouses.GetLowStockProducts()).Select(i => i.ProductId).ShouldBe([mug.Id]);
        (await warehouses.GetWarehouseInventory(main.Id, lowStockOnly: true)).Select(i => i.ProductId).ShouldBe([mug.Id]);
        (await warehouses.GetLowStockProducts(old.Id)).ShouldBeEmpty();
        (await warehouses.GetWarehouseInventory(old.Id)).ShouldHaveSingleItem("the stock itself stays visible");

        var resources = new McpResourceProvider(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            _fixture.ServiceProvider);
        var summary = await resources.ReadResourceAsync(McpResourceProvider.CatalogSummaryUri, CatalogReader(), "https://shop.example.com");
        JsonDocument.Parse(summary.Text!).RootElement.GetProperty("lowStockCount").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task Warnings_AreSentOnlyForStockTheShopSellsFrom()
    {
        var (mug, main, old) = await SeedAsync();
        var publisher = new RecordingNotificationPublisher(_fixture.GetService<IMerchelloNotificationPublisher>());
        var inventory = ActivatorUtilities.CreateInstance<InventoryService>(_fixture.ServiceProvider, publisher);
        var warehouses = ActivatorUtilities.CreateInstance<WarehouseService>(_fixture.ServiceProvider, publisher);

        foreach (var warehouse in new[] { old, main })
        {
            (await inventory.AllocateStockAsync(mug.Id, warehouse.Id, 1)).Success.ShouldBeTrue();
            (await warehouses.SetProductStock(new SetProductStockParameters
            {
                ProductId = mug.Id,
                WarehouseId = warehouse.Id,
                Stock = 1
            })).Success.ShouldBeTrue();
        }

        publisher.Published.OfType<LowStockNotification>().Select(n => (n.ProductId, n.WarehouseId, n.CurrentStock))
            .ShouldBe([(mug.Id, main.Id, 3), (mug.Id, main.Id, 1)]);
    }

    [Theory]
    [InlineData("set")]
    [InlineData("adjust")]
    [InlineData("allocate")]
    public async Task AFailedWarning_LeavesTheSavedChangeAndTheNewDefaultVariant(string change)
    {
        var data = _fixture.CreateDataBuilder();
        var main = data.CreateWarehouse("Main", "GB");
        var root = data.CreateProductRoot("Mug");
        data.AddWarehouseToProductRoot(root, main);
        var small = data.CreateProduct("Small", root, 10m);
        data.CreateProductWarehouse(small, main, stock: 2, reservedStock: change == "allocate" ? 2 : 0);
        var large = data.CreateProduct("Large", root, 12m, isDefault: false);
        data.CreateProductWarehouse(large, main, stock: 9);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher.Setup(p => p.PublishAsync(It.IsAny<LowStockNotification>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The mail server is down."));
        publisher.Setup(p => p.PublishCancelableAsync(It.IsAny<StockAllocatingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var warehouses = ActivatorUtilities.CreateInstance<WarehouseService>(_fixture.ServiceProvider, publisher.Object);
        var inventory = ActivatorUtilities.CreateInstance<InventoryService>(_fixture.ServiceProvider, publisher.Object);

        var result = change switch
        {
            "set" => await warehouses.SetProductStock(new SetProductStockParameters { ProductId = small.Id, WarehouseId = main.Id, Stock = 0 }),
            "adjust" => await warehouses.AdjustStock(new StockAdjustmentParameters { ProductId = small.Id, WarehouseId = main.Id, Adjustment = -2 }),
            _ => await inventory.AllocateStockAsync(small.Id, main.Id, 2)
        };

        result.Success.ShouldBeTrue();
        publisher.Verify(p => p.PublishAsync(It.IsAny<LowStockNotification>(), CancellationToken.None), Times.Once);
        await using var db = _fixture.CreateDbContext();
        (await db.ProductWarehouses.SingleAsync(pw => pw.ProductId == small.Id)).Stock.ShouldBe(0);
        (await db.Products.SingleAsync(p => p.ProductRootId == root.Id && p.Default)).Id.ShouldBe(large.Id);
    }

    /// <summary>The caller leaves as soon as the stock is saved, and the handler fails. Everything after it still happens.</summary>
    [Theory]
    [InlineData("set")]
    [InlineData("adjust")]
    [InlineData("transfer")]
    [InlineData("variant")]
    public async Task AFailedAnnouncement_LeavesTheSavedChange(string change)
    {
        var data = _fixture.CreateDataBuilder();
        var main = data.CreateWarehouse("Main", "GB");
        var other = data.CreateWarehouse("Other", "GB");
        var root = data.CreateProductRoot("Mug");
        data.AddWarehouseToProductRoot(root, main);
        var small = data.CreateProduct("Small", root, 10m);
        data.CreateProductWarehouse(small, main, stock: 2);
        var large = data.CreateProduct("Large", root, 12m, isDefault: false);
        data.CreateProductWarehouse(large, main, stock: 9);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        using var caller = new CancellationTokenSource();
        List<object> published = [];
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher.Setup(p => p.PublishAsync(It.IsAny<StockAdjustedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<StockAdjustedNotification, CancellationToken>((n, _) =>
            {
                published.Add(n);
                caller.Cancel();
            })
            .ThrowsAsync(new InvalidOperationException("The handler failed."));
        publisher.Setup(p => p.PublishAsync(It.IsAny<LowStockNotification>(), It.IsAny<CancellationToken>()))
            .Callback<LowStockNotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);
        var warehouses = ActivatorUtilities.CreateInstance<WarehouseService>(_fixture.ServiceProvider, publisher.Object);
        var products = ActivatorUtilities.CreateInstance<ProductService>(_fixture.ServiceProvider, publisher.Object);

        var result = change switch
        {
            "variant" => await products.UpdateVariantStock(
                new UpdateVariantStockParameters { VariantId = small.Id, WarehouseId = main.Id, Stock = 0 }, caller.Token),
            "set" => await warehouses.SetProductStock(new SetProductStockParameters { ProductId = small.Id, WarehouseId = main.Id, Stock = 0 }, caller.Token),
            "adjust" => await warehouses.AdjustStock(new StockAdjustmentParameters { ProductId = small.Id, WarehouseId = main.Id, Adjustment = -2 }, caller.Token),
            _ => await warehouses.TransferStock(
                new TransferStockParameters { ProductId = small.Id, FromWarehouseId = main.Id, ToWarehouseId = other.Id, Quantity = 2 }, caller.Token)
        };

        result.Success.ShouldBeTrue();
        published.OfType<StockAdjustedNotification>().Count().ShouldBe(change == "transfer" ? 2 : 1);
        published.OfType<LowStockNotification>().Count().ShouldBe(change == "variant" ? 0 : 1); // that one never warns
        await using var db = _fixture.CreateDbContext();
        (await db.ProductWarehouses.SingleAsync(pw => pw.ProductId == small.Id && pw.WarehouseId == main.Id)).Stock.ShouldBe(0);
        if (change != "transfer") // moved stock is still for sale
        {
            (await db.Products.SingleAsync(p => p.ProductRootId == root.Id && p.Default)).Id.ShouldBe(large.Id);
        }
    }

    /// <summary>
    /// A mug with 4 at the main warehouse and 4 at an old one that staff took off the product, a digital product and an
    /// exploded bundle that both have an empty stock record.
    /// </summary>
    private async Task<(Product Mug, Warehouse Main, Warehouse Old)> SeedAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var main = data.CreateWarehouse("Main", "GB");
        var old = data.CreateWarehouse("Old", "GB");
        Product Add(string name, params Warehouse[] linked)
        {
            var root = data.CreateProductRoot(name);
            foreach (var warehouse in linked)
            {
                data.AddWarehouseToProductRoot(root, warehouse);
            }

            return data.CreateProduct(name, root, 10m);
        }

        var mug = Add("Mug", main, old);
        data.CreateProductWarehouse(mug, main, stock: 4, reservedStock: 1);
        data.CreateProductWarehouse(mug, old, stock: 4, reservedStock: 1);
        var manual = Add("Manual", main);
        manual.ProductRoot.IsDigitalProduct = true;
        data.CreateProductWarehouse(manual, main, stock: 0);
        var kit = Add("Kit", main);
        kit.IsBundle = true;
        kit.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        data.CreateProductWarehouse(kit, main, stock: 0);
        var part = Add("Part", main);
        data.CreateProductWarehouse(part, main, stock: 50);
        _fixture.DbContext.ProductBundleComponents.Add(new ProductBundleComponent { BundleProductId = kit.Id, ComponentProductId = part.Id });
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await _fixture.GetService<IProductService>().UpdateProductRoot(
            mug.ProductRootId,
            new UpdateProductRootDto { WarehouseIds = [main.Id] })).Success.ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        (await db.ProductWarehouses.CountAsync(pw => pw.ProductId == mug.Id)).ShouldBe(2, "the product page keeps the stock record");
        return (mug, main, old);
    }

    private static AuthenticatedMcpContext CatalogReader()
    {
        HashSet<string> scopes = [McpScopes.McpRead, McpScopes.CatalogRead];
        return new AuthenticatedMcpContext
        {
            CredentialKind = "oauth",
            CredentialId = "low-stock",
            CredentialPrefix = "mch_mcp",
            UserKey = Guid.NewGuid(),
            UserName = "tester",
            GrantedScopes = scopes,
            EffectiveScopes = scopes,
            EffectivePermissions = new HashSet<string>([MerchelloPermissions.Catalog.Read]),
            AllowWriteProposals = false
        };
    }
}
