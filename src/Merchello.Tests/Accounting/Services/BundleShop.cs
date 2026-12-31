using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// A shop that packs its own orders and sells a set of two mugs and a plate. A bowl is not in the set yet. Other customers
/// have reserved one plate and three bowls. There are ten of each.
/// </summary>
internal sealed class BundleShop(ServiceTestFixture fixture)
{
    private Product _mug = null!;
    private Product _plate = null!;
    private Product _bowl = null!;
    private bool _isOwnStock;

    public Product Set { get; private set; } = null!;

    public Guid WarehouseId { get; private set; }

    public Guid ShippingOptionId { get; private set; }

    /// <summary>What staff can do with the set while it is on open orders.</summary>
    public static TheoryData<string> Changes() => ["other part", "other quantity", "one product", "packed set"];

    public async Task<BundleShop> OpenAsync(bool allowBackorder = false)
    {
        var builder = fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "GB" }]);
        var tax = builder.CreateTaxGroup("Standard", 20m);
        ShippingOptionId = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m).Id;
        _mug = Create("MUG", reserved: 0);
        _plate = Create("PLATE", reserved: 1);
        _bowl = Create("BOWL", reserved: 3);
        var root = builder.CreateProductRoot("Set", tax);
        builder.AddWarehouseToProductRoot(root, warehouse);
        Set = builder.CreateProduct("Set", root, price: 30m);
        Set.Sku = "SET";
        await builder.SaveChangesAsync();
        WarehouseId = warehouse.Id;
        await new BundleTestCatalog(fixture).SaveBundleAsync(Set, (_mug, 2), (_plate, 1));
        fixture.DbContext.ChangeTracker.Clear();
        return this;

        Product Create(string sku, int reserved)
        {
            var product = builder.CreateProduct(sku, builder.CreateProductRoot(sku, tax), price: 10m);
            product.Sku = sku;
            builder.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: reserved, trackStock: true).AllowBackorder = allowBackorder;
            return product;
        }
    }

    /// <summary>A shop whose set is packed already and has stock of its own.</summary>
    public async Task<BundleShop> OpenWithPackedSetAsync(bool trackStock)
    {
        await OpenAsync();
        _isOwnStock = true;
        await ChangeSetAsync("packed set");
        var set = await fixture.DbContext.Products.SingleAsync(p => p.Id == Set.Id);
        var warehouse = await fixture.DbContext.Warehouses.SingleAsync(w => w.Id == WarehouseId);
        var builder = fixture.CreateDataBuilder();
        builder.CreateProductWarehouse(set, warehouse, stock: 10, reservedStock: 0, trackStock: trackStock);
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return this;
    }

    /// <summary>What the shop says when the set becomes one that is sent as separate parts, or null.</summary>
    public Task<string?> SendAsPartsAsync() => SetModeAsync(BundleFulfilmentMode.ExplodeComponents);

    /// <summary>What the shop says when the set is sent in this way from now on, or null.</summary>
    public async Task<string?> SetModeAsync(BundleFulfilmentMode mode)
    {
        using var scope = fixture.CreateScope();
        var saved = await scope.ServiceProvider.GetRequiredService<IProductBundleService>().SaveBundleConfigAsync(Set.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = mode,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = _mug.Id, Quantity = 2 }]
        });
        fixture.DbContext.ChangeTracker.Clear();
        return saved.Success ? null : saved.Messages.Single().Message;
    }

    /// <summary>A shopper orders this many sets.</summary>
    public async Task<Order> OrderAsync(int units)
    {
        var product = await fixture.DbContext.Products.Include(p => p.ProductRoot).AsNoTracking().SingleAsync(p => p.Id == Set.Id);
        var checkout = fixture.GetService<ICheckoutService>();
        var builder = fixture.CreateDataBuilder();
        var basket = checkout.CreateBasket("GBP");
        basket.BillingAddress = builder.CreateTestAddress(email: "john@example.com", countryCode: "GB");
        basket.ShippingAddress = builder.CreateTestAddress(email: "john@example.com", countryCode: "GB");
        await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(product, units), "GB");
        await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        var started = await checkout.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = "GB",
            AutoSelectShipping = true,
            Email = "john@example.com"
        });
        started.Success.ShouldBeTrue(string.Join("; ", started.Messages.Select(message => message.Message)));
        var group = started.ResultObject!.GroupingResult.Groups.ShouldHaveSingleItem();
        var result = await fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(started.ResultObject.Basket, new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress,
            SelectedShippingOptions = new Dictionary<Guid, string> { [group.GroupId] = group.AvailableShippingOptions.First().SelectionKey }
        });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(message => message.Message)));
        fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!.Orders!.Single();
    }

    public async Task ChangeSetAsync(string change)
    {
        var catalog = new BundleTestCatalog(fixture);
        switch (change)
        {
            case "other part":
                await catalog.SaveBundleAsync(Set, (_mug, 2), (_bowl, 1));
                break;
            case "other quantity":
                await catalog.SaveBundleAsync(Set, (_mug, 1), (_plate, 3));
                break;
            case "one product":
                await fixture.DbContext.Products.Where(p => p.Id == Set.Id).ExecuteUpdateAsync(set => set.SetProperty(p => p.IsBundle, false));
                break;
            case "packed set":
                await catalog.SaveBundleAsync(Set, BundleFulfilmentMode.PrePacked, (_mug, 2, false), (_plate, 1, false));
                break;
        }

        fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>Stock and reservations, for example "MUG 10/4, PLATE 10/3, BOWL 10/3".</summary>
    public async Task<string> GetStockAsync()
    {
        fixture.DbContext.ChangeTracker.Clear();
        await using var db = fixture.CreateDbContext();
        var rows = await db.ProductWarehouses.AsNoTracking().ToDictionaryAsync(row => row.ProductId);
        return string.Join(", ", new[] { _mug, _plate, _bowl }.Concat(_isOwnStock ? [Set] : []).Select(p => $"{p.Sku} {rows[p.Id].Stock}/{rows[p.Id].ReservedStock}"));
    }

    public async Task SetStockAsync(string sku, int stock)
    {
        await fixture.DbContext.ProductWarehouses.Where(row => row.Product.Sku == sku).ExecuteUpdateAsync(set => set.SetProperty(row => row.Stock, stock));
        fixture.DbContext.ChangeTracker.Clear();
    }

    public async Task<Guid> GetLineIdAsync(Guid orderId) =>
        await fixture.DbContext.LineItems.AsNoTracking().Where(line => line.OrderId == orderId && line.ProductId == Set.Id).Select(line => line.Id).SingleAsync();
}
