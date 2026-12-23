using System.Security.Cryptography;
using System.Text;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.Fulfilment.Providers.ShipBob;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// An order that waits at ShipBob for 3 x SKU-A and 2 x SKU-B, with 10 of each in stock, while another customer has
/// 4 of each reserved. Events go through the real webhook endpoint, provider and services; only ShipBob itself is fake.
/// </summary>
internal sealed class ShipBobOrderScenario
{
    public const int ShipBobOrderId = 777;
    public const int Stock = 10;
    public const int ReservedByOthers = 4;

    /// <summary>The form ShipBob shows: base64 after the prefix.</summary>
    public const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";

    public static readonly (string Sku, int Quantity)[] Ordered = [("SKU-A", 3), ("SKU-B", 2)];

    private readonly ServiceTestFixture _fixture;
    private int _messages;

    private ShipBobOrderScenario(ServiceTestFixture fixture) => _fixture = fixture;

    public FakeShipBobApi Api { get; } = new();

    public Guid OrderId { get; private set; }

    public Guid InvoiceId { get; private set; }

    public Guid ConfigurationId { get; private set; }

    public static string Reference => ShipBobOrderId.ToString();

    private IFulfilmentService Fulfilment => _fixture.GetService<IFulfilmentService>();

    public static async Task<ShipBobOrderScenario> CreateAsync(ServiceTestFixture fixture, OrderStatus status = OrderStatus.Processing)
    {
        var scenario = new ShipBobOrderScenario(fixture);
        var builder = fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("3PL", "US");
        var config = builder.CreateFulfilmentProviderConfiguration("shipbob", "ShipBob");
        var invoice = builder.CreateInvoice("buyer@example.com", total: 100m);
        var order = builder.CreateOrder(invoice, warehouse, status: status);
        order.FulfilmentProviderConfigurationId = config.Id;
        order.FulfilmentProviderReference = Reference;
        foreach (var (sku, quantity) in Ordered)
        {
            var product = builder.CreateProduct(sku, builder.CreateProductRoot(sku), price: 10m);
            product.Sku = sku;
            builder.CreateProductWarehouse(product, warehouse, stock: Stock, reservedStock: ReservedByOthers + quantity, trackStock: true);
            builder.CreateLineItem(order, product, quantity: quantity).Sku = sku;
        }

        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        (scenario.OrderId, scenario.InvoiceId, scenario.ConfigurationId) = (order.Id, invoice.Id, config.Id);
        return scenario;
    }

    /// <summary>
    /// An order for one KIT (2 x COMP and 1 x PART), sold as its components. Another customer holds 4 of each.
    /// </summary>
    public static async Task<ShipBobOrderScenario> CreateBundleAsync(ServiceTestFixture fixture)
    {
        var scenario = new ShipBobOrderScenario(fixture);
        var builder = fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("3PL", "US");
        var config = builder.CreateFulfilmentProviderConfiguration("shipbob", "ShipBob");
        var bundle = CreateBundle(fixture, builder, warehouse, quantity: 1);
        var invoice = builder.CreateInvoice("kit@example.com", total: 20m);
        var order = builder.CreateOrder(invoice, warehouse, status: OrderStatus.Processing);
        order.FulfilmentProviderConfigurationId = config.Id;
        order.FulfilmentProviderReference = Reference;
        builder.CreateLineItem(order, bundle, quantity: 1).Sku = "KIT";
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        (scenario.OrderId, scenario.InvoiceId, scenario.ConfigurationId) = (order.Id, invoice.Id, config.Id);
        return scenario;
    }

    /// <summary>
    /// Adds a line for a product that is already in the warehouse, and reserves it.
    /// </summary>
    public async Task AddLineAsync(string sku, int quantity)
    {
        var db = _fixture.DbContext;
        var order = await db.Orders.SingleAsync(o => o.Id == OrderId);
        var product = await db.Products.Include(p => p.ProductRoot).ThenInclude(r => r.TaxGroup).SingleAsync(p => p.Sku == sku);
        _fixture.CreateDataBuilder().CreateLineItem(order, product, quantity: quantity).Sku = sku;
        (await db.ProductWarehouses.SingleAsync(x => x.ProductId == product.Id)).ReservedStock += quantity;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    /// <summary>
    /// Adds a line of KITs (2 x COMP and 1 x PART each) to the order.
    /// </summary>
    public async Task AddBundleAsync(int quantity)
    {
        var db = _fixture.DbContext;
        var builder = _fixture.CreateDataBuilder();
        var order = await db.Orders.SingleAsync(o => o.Id == OrderId);
        var warehouse = await db.Warehouses.SingleAsync(w => w.Id == order.WarehouseId);
        builder.CreateLineItem(order, CreateBundle(_fixture, builder, warehouse, quantity), quantity: quantity).Sku = "KIT";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    /// <summary>
    /// What a merchant can do to a product after the order was placed.
    /// </summary>
    public async Task EditCatalogueAsync(string edit)
    {
        var db = _fixture.DbContext;
        var component = await db.Products.SingleAsync(p => p.Name == "COMP");
        var link = await db.ProductBundleComponents.SingleOrDefaultAsync(x => x.ComponentProductId == component.Id);
        switch (edit)
        {
            case "sku":
                component.Sku += "-NEW";
                break;
            case "removed" when link != null:
                db.ProductBundleComponents.Remove(link);
                break;
            case "quantity" when link != null:
                link.Quantity = link.Quantity == 1 ? 3 : 1;
                break;
            case "no bundle":
                (await db.Products.SingleAsync(p => p.Name == "Kit")).IsBundle = false;
                break;
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    /// <summary>
    /// Takes away what this version records about the order, as if the version before it had handled everything so far.
    /// </summary>
    public async Task ForgetRecordsAsync(bool withBundleComponents = false)
    {
        var order = await _fixture.DbContext.Orders.Include(o => o.Shipments).SingleAsync(o => o.Id == OrderId);
        order.ExtendedData.Remove("Fulfilment:SeenBeforeSent");
        order.ExtendedData.Remove("Fulfilment:BundleContents");
        foreach (var parcel in order.Shipments!)
        {
            parcel.ExtendedData.Remove("Fulfilment:ParcelGoods").ShouldBeTrue();
            if (withBundleComponents)
            {
                parcel.ExtendedData.Remove("Fulfilment:ExplodedBundleComponents");
            }
        }

        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// Sends an event the way ShipBob does. The payload only names the parcel, because ShipBob does not document it.
    /// </summary>
    public async Task<int> SendEventAsync(string topic, int parcelId, string? savedSecret = null, byte[]? signingKey = null, string? messageId = null)
    {
        var body = $$"""{"id":{{parcelId}},"order_id":{{ShipBobOrderId}}}""";
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        messageId ??= $"msg_{++_messages}";
        var key = signingKey ?? Convert.FromBase64String(Secret["whsec_".Length..]);
        var signature = Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{messageId}.{timestamp}.{body}")));

        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Request.Headers["x-webhook-topic"] = topic;
        context.Request.Headers["webhook-id"] = messageId;
        context.Request.Headers["webhook-timestamp"] = timestamp;
        context.Request.Headers["webhook-signature"] = $"v1,{signature}";

        using var provider = await Api.CreateProviderAsync(savedSecret ?? Secret);
        var registered = new RegisteredFulfilmentProvider(provider, new FulfilmentProviderConfiguration
        {
            Id = ConfigurationId,
            ProviderKey = "shipbob",
            IsEnabled = true
        });
        var manager = new Mock<IFulfilmentProviderManager>();
        manager.Setup(m => m.GetProviderAsync("shipbob", true, It.IsAny<CancellationToken>())).ReturnsAsync(registered);
        var controller = new FulfilmentWebhookController(manager.Object, Fulfilment, NullLogger<FulfilmentWebhookController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };

        var response = await controller.HandleWebhook("shipbob", CancellationToken.None);
        _fixture.DbContext.ChangeTracker.Clear();
        return response.ShouldBeAssignableTo<ObjectResult>()!.StatusCode ?? 0;
    }

    /// <summary>
    /// Reads the order at ShipBob the way the polling job does.
    /// </summary>
    public async Task PollAsync()
    {
        using var provider = await Api.CreateProviderAsync();
        var orders = await Fulfilment.GetOrdersForPollingAsync(ConfigurationId);
        foreach (var update in await provider.PollOrderStatusAsync(orders.Select(o => o.FulfilmentProviderReference!).ToList()))
        {
            var result = await Fulfilment.ProcessStatusUpdateAsync(update with { ProviderConfigurationId = ConfigurationId, ProviderKey = "shipbob" });
            result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        }

        _fixture.DbContext.ChangeTracker.Clear();
    }

    public async Task ReportStatusAsync(OrderStatus status, string providerStatus = "Reported")
    {
        var result = await Fulfilment.ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
        {
            ProviderReference = Reference,
            ProviderStatus = providerStatus,
            MappedStatus = status,
            StatusDate = DateTime.UtcNow,
            ProviderConfigurationId = ConfigurationId,
            ProviderKey = "shipbob"
        });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// The order the way an earlier version left it when polling reported this status: sent, and nothing known of its parcels.
    /// </summary>
    public async Task SendByEarlierVersionAsync(OrderStatus status)
    {
        await ReportStatusAsync(status);
        var order = await _fixture.DbContext.Orders.SingleAsync(o => o.Id == OrderId);
        order.ExtendedData.Remove("Fulfilment:SeenBeforeSent").ShouldBeTrue();
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    public async Task ReportShipmentAsync(string shipmentId, params (string Sku, int Quantity)[] items)
    {
        var result = await Fulfilment.ProcessShipmentUpdateAsync(CreateShipmentUpdate(shipmentId, items));
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
    }

    public FulfilmentShipmentUpdate CreateShipmentUpdate(string shipmentId, params (string Sku, int Quantity)[] items) => new()
    {
        ProviderReference = Reference,
        ProviderShipmentId = shipmentId,
        TrackingNumber = $"TRACK-{shipmentId}",
        ShippedDate = DateTime.UtcNow,
        Items = items.Length == 0
            ? null
            : items.Select(i => new FulfilmentShippedItem { Sku = i.Sku, QuantityShipped = i.Quantity }).ToList(),
        ProviderConfigurationId = ConfigurationId,
        ProviderKey = "shipbob"
    };

    public async Task<Order> GetOrderAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Orders.AsNoTracking()
            .Include(o => o.Shipments)
            .Include(o => o.Invoice)
            .AsSplitQuery()
            .SingleAsync(o => o.Id == OrderId);
    }

    private static Product CreateBundle(ServiceTestFixture fixture, TestDataBuilder builder, Warehouse warehouse, int quantity)
    {
        var bundle = builder.CreateProduct("Kit", builder.CreateProductRoot("Kit"), price: 20m);
        bundle.Sku = "KIT";
        bundle.IsBundle = true;
        bundle.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        builder.CreateProductWarehouse(bundle, warehouse, stock: 0, trackStock: false);
        foreach (var (sku, perBundle) in new[] { ("COMP", 2), ("PART", 1) })
        {
            var component = builder.CreateProduct(sku, builder.CreateProductRoot(sku), price: 5m);
            component.Sku = sku;
            builder.CreateProductWarehouse(
                component, warehouse, stock: Stock, reservedStock: ReservedByOthers + (perBundle * quantity), trackStock: true);
            fixture.DbContext.ProductBundleComponents.Add(new ProductBundleComponent
            {
                BundleProductId = bundle.Id,
                ComponentProductId = component.Id,
                Quantity = perBundle
            });
        }

        return bundle;
    }

    /// <summary>
    /// The stock of a product, by the SKU it had when the scenario was made.
    /// </summary>
    public async Task<(int Stock, int Reserved)> GetStockAsync(string sku)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductWarehouses.AsNoTracking()
            .Where(x => x.Product.Name == sku)
            .Select(x => new ValueTuple<int, int>(x.Stock, x.ReservedStock))
            .SingleAsync();
    }
}
