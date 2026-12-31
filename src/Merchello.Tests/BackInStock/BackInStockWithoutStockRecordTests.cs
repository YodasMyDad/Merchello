using Merchello.Core;
using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.BackInStock.Services.Parameters;
using Merchello.Core.Email.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.BackInStock;

/// <summary>
/// The waitlist stays open, and no email goes out, as long as checkout refuses the variant.
/// </summary>
[Collection("Integration Tests")]
public class BackInStockWithoutStockRecordTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public BackInStockWithoutStockRecordTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private IBackInStockService Waitlist => _fixture.GetService<IBackInStockService>();

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Shopper_GetsOneEmail_OnlyWhenCheckoutCanSellTheVariant(bool hasLinkedWarehouse, bool hasStockElsewhere)
    {
        var builder = _fixture.CreateDataBuilder();
        var main = CreateWarehouse(builder, "Main");
        var other = CreateWarehouse(builder, "Other");
        var root = builder.CreateProductRoot("Mug");
        var variant = builder.CreateProduct("Mug", root, 25m);
        if (hasLinkedWarehouse)
        {
            builder.AddWarehouseToProductRoot(root, main);
        }

        if (hasStockElsewhere)
        {
            builder.CreateProductWarehouse(variant, other, stock: 9);
        }

        await builder.SaveChangesAsync();
        await EnableEmailAsync();

        (await CanCheckoutSellAsync(variant.Id)).ShouldBeFalse();
        (await Waitlist.GetProductStatusAsync(variant.Id)).CanSubscribe.ShouldBeTrue();
        var subscribed = await Waitlist.SubscribeAsync(new SubscribeBackInStockParameters { ProductId = variant.Id, Email = "shopper@example.com" });
        subscribed.Success.ShouldBeTrue(string.Join("; ", subscribed.Messages.Select(m => m.Message)));
        (await Waitlist.ProcessRestockNotificationsAsync()).ShouldBe(0);
        (await CountEmailsAsync()).ShouldBe(0);

        await using (var db = _fixture.CreateDbContext())
        {
            if (!hasLinkedWarehouse)
            {
                db.ProductRootWarehouses.Add(new ProductRootWarehouse { ProductRootId = root.Id, WarehouseId = main.Id });
            }

            db.ProductWarehouses.Add(new ProductWarehouse { ProductId = variant.Id, WarehouseId = main.Id, Stock = 3, TrackStock = true });
            await db.SaveChangesAsync();
        }

        (await CanCheckoutSellAsync(variant.Id)).ShouldBeTrue();
        (await Waitlist.ProcessRestockNotificationsAsync()).ShouldBe(1);
        (await Waitlist.ProcessRestockNotificationsAsync()).ShouldBe(0);
        (await CountEmailsAsync()).ShouldBe(1);
    }

    private static Warehouse CreateWarehouse(TestDataBuilder builder, string name)
    {
        var warehouse = builder.CreateWarehouse(name, "US");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US" }]);
        return warehouse;
    }

    private async Task<bool> CanCheckoutSellAsync(Guid variantId) =>
        (await _fixture.GetService<IWarehouseService>().SelectWarehouseForProduct(new SelectWarehouseForProductParameters
        {
            Product = (await _fixture.GetService<IProductService>().GetVariantsByIds([variantId])).Single(),
            ShippingAddress = new Address { CountryCode = "US" },
            Quantity = 1
        })).Success;

    private async Task EnableEmailAsync()
    {
        await using var db = _fixture.CreateDbContext();
        db.EmailConfigurations.Add(new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "Back in stock",
            Topic = Constants.EmailTopics.InventoryBackInStock,
            Enabled = true,
            TemplatePath = "BackInStockNotification.cshtml",
            ToExpression = "{{customer.email}}",
            SubjectExpression = "Back in stock"
        });
        await db.SaveChangesAsync();
    }

    private async Task<int> CountEmailsAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.OutboundDeliveries.CountAsync(d => d.Topic == Constants.EmailTopics.InventoryBackInStock);
    }
}
