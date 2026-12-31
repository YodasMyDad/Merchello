using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// Three orders at a fulfilment provider, one of them reopened by a late payment without its stock, next to a customer who
/// has everything else reserved. Random provider reports, parcels, holds and actions by staff. After every step nobody has
/// used what others reserved, and in the end, when every parcel is back and every order is cancelled, all stock is there.
/// </summary>
[Collection("Integration Tests")]
public class OrderStockJourneyTests : IClassFixture<ServiceTestFixture>
{
    private const int Steps = 24;

    private readonly ServiceTestFixture _fixture;
    private readonly Dictionary<Guid, string> _references = [];
    private readonly Dictionary<Guid, (int Stock, int Others)> _start = [];
    private readonly List<string> _log = [];
    private Guid _configurationId;
    private int _nextParcel;

    public OrderStockJourneyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    /// <summary>
    /// The variables run other or more seeds, for a longer search by hand.
    /// </summary>
    public static TheoryData<int> Seeds()
    {
        var from = int.Parse(Environment.GetEnvironmentVariable("MERCHELLO_STOCK_SEED") ?? "1");
        var count = int.Parse(Environment.GetEnvironmentVariable("MERCHELLO_STOCK_SEEDS") ?? "24");
        return [.. Enumerable.Range(from, count)];
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task StockAndReservations_AlwaysAddUp(int seed)
    {
        var random = new Random(seed);
        await SeedAsync(random, spare: seed % 3 == 0 ? 6 : 0);
        await AssertAddsUpAsync(seed);
        for (var step = 0; step < Steps; step++)
        {
            await ActAsync(random, _references.Keys.ElementAt(random.Next(_references.Count)));
            await AssertAddsUpAsync(seed);
        }

        await EndEverythingAsync();
        await AssertAddsUpAsync(seed);

        await using var db = _fixture.CreateDbContext();
        var gone = (await db.Orders.AsNoTracking().ToListAsync())
            .SelectMany(order => Core.Fulfilment.Services.FulfilmentService.ReadQuantities(order, "Fulfilment:StatusAllocatedQuantities"))
            .GroupBy(item => Guid.ParseExact(item.Key[33..], "N"))
            .ToDictionary(group => group.Key, group => group.Sum(item => item.Value));
        foreach (var row in await db.ProductWarehouses.AsNoTracking().Where(pw => pw.TrackStock).ToListAsync())
        {
            var (stock, others) = _start[row.ProductId];
            (row.Stock, row.ReservedStock).ShouldBe((stock - gone.GetValueOrDefault(row.ProductId), others), Describe(seed));
        }
    }

    private async Task SeedAsync(Random random, int spare)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("3PL", "US");
        var configuration = builder.CreateFulfilmentProviderConfiguration("shipbob", "ShipBob");
        _configurationId = configuration.Id;

        var products = new[] { "A", "B", "COMP", "PART" }.ToDictionary(sku => sku, sku =>
        {
            var product = builder.CreateProduct(sku, builder.CreateProductRoot(sku), price: 10m);
            product.Sku = sku;
            return product;
        });
        var kit = builder.CreateProduct("KIT", builder.CreateProductRoot("KIT"), price: 20m);
        kit.Sku = "KIT";
        kit.IsBundle = true;
        kit.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        builder.CreateProductWarehouse(kit, warehouse, stock: 0, trackStock: false);
        _fixture.DbContext.ProductBundleComponents.AddRange(
            new ProductBundleComponent { BundleProductId = kit.Id, ComponentProductId = products["COMP"].Id, Quantity = 2 },
            new ProductBundleComponent { BundleProductId = kit.Id, ComponentProductId = products["PART"].Id, Quantity = 1 });

        var reserved = products.Keys.ToDictionary(sku => sku, _ => 0);
        for (var i = 0; i < 3; i++)
        {
            var isLate = i == 2;
            var invoice = builder.CreateInvoice($"buyer{i}@example.com", total: 100m);
            var order = builder.CreateOrder(invoice, warehouse, status: isLate ? OrderStatus.OnHold : OrderStatus.Processing);
            order.FulfilmentProviderConfigurationId = _configurationId;
            order.FulfilmentProviderReference = $"REF-{i}";
            _references[order.Id] = order.FulfilmentProviderReference;
            Dictionary<Guid, int> missing = [];
            foreach (var sku in new[] { "A", "B", "KIT" }.Where(_ => random.Next(4) > 0).DefaultIfEmpty("A"))
            {
                var quantity = random.Next(1, 5);
                var product = sku == "KIT" ? kit : products[sku];
                var line = builder.CreateLineItem(order, product, quantity: quantity);
                line.Sku = sku;
                var lacking = isLate ? random.Next(quantity + 1) : 0;
                missing[line.Id] = lacking;
                foreach (var (part, perUnit) in sku == "KIT" ? [("COMP", 2), ("PART", 1)] : new[] { (sku, 1) })
                {
                    reserved[part] += (quantity - lacking) * perUnit;
                }
            }

            UnreservedStock.Set(order, missing);
        }

        foreach (var (sku, product) in products)
        {
            var others = random.Next(2, 8);
            var stock = reserved[sku] + others + spare;
            builder.CreateProductWarehouse(product, warehouse, stock: stock, reservedStock: reserved[sku] + others, trackStock: true);
            _start[product.Id] = (stock, others);
        }

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task ActAsync(Random random, Guid orderId)
    {
        var order = await LoadAsync(orderId);
        var active = order.Shipments!.Where(s => s.Status != ShipmentStatus.Cancelled).ToList();
        switch (random.Next(13))
        {
            case 0 or 1 or 2:
                await ReportParcelAsync(random, order);
                break;
            case 3:
                await ReportStatusAsync(orderId, OrderStatus.Shipped);
                break;
            case 4:
                await ReportStatusAsync(orderId, random.Next(4) switch
                {
                    0 => OrderStatus.Cancelled,
                    1 => OrderStatus.OnHold,
                    2 => OrderStatus.Completed,
                    _ => OrderStatus.Processing
                });
                break;
            case 5 when active.FirstOrDefault(s => s.ProviderShipmentId != null) is { } parcel:
                Log(orderId, $"provider cancels {parcel.ProviderShipmentId}");
                await Fulfilment.ProcessShipmentUpdateAsync(CreateUpdate(orderId, parcel.ProviderShipmentId!, null) with { IsCancelled = true });
                break;
            case 6 or 7:
                var units = order.LineItems!
                    .Select(line => (line.Id, Units: random.Next(Math.Min(3, line.Quantity) + 1)))
                    .Where(x => x.Units > 0)
                    .ToDictionary(x => x.Id, x => x.Units);
                var created = await Shipments.CreateShipmentAsync(new CreateShipmentParameters
                {
                    OrderId = orderId,
                    LineItems = units,
                    MarkAsShipped = random.Next(2) == 0
                });
                Log(orderId, $"staff send {string.Join(",", units.Values)}: {created.Success} {created.Messages.FirstOrDefault()?.Message}");
                break;
            case 8 when active.Count > 0:
                await RemoveParcelAsync(orderId, active[random.Next(active.Count)], isDeleted: random.Next(2) == 0);
                break;
            case 9:
                await SetStatusAsync(orderId, OrderStatus.OnHold);
                break;
            case 10:
                await SetStatusAsync(orderId, OrderStatus.Processing);
                break;
            case 12:
                await SetStatusAsync(orderId, random.Next(2) == 0 ? OrderStatus.Shipped : OrderStatus.Completed);
                break;
            case 11 when random.Next(3) == 0:
                Log(orderId, "staff cancel the order");
                await Invoices.CancelOrderAsync(orderId, "test");
                break;
        }

        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task EndEverythingAsync()
    {
        foreach (var orderId in _references.Keys)
        {
            foreach (var parcel in (await LoadAsync(orderId)).Shipments!.Where(s => s.Status != ShipmentStatus.Cancelled))
            {
                await RemoveParcelAsync(orderId, parcel, isDeleted: true);
            }

            Log(orderId, "staff cancel the order at the end");
            await Invoices.CancelOrderAsync(orderId, "test");
            _fixture.DbContext.ChangeTracker.Clear();
        }
    }

    private async Task RemoveParcelAsync(Guid orderId, Shipment parcel, bool isDeleted)
    {
        Log(orderId, $"staff {(isDeleted ? "delete" : "cancel")} parcel {parcel.ProviderShipmentId ?? "by hand"}");
        if (isDeleted)
        {
            await Shipments.DeleteShipmentAsync(parcel.Id);
        }
        else
        {
            await Shipments.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters { ShipmentId = parcel.Id, NewStatus = ShipmentStatus.Cancelled });
        }

        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task ReportParcelAsync(Random random, Order order)
    {
        var skus = order.LineItems!.SelectMany(line => line.Sku == "KIT" ? ["KIT", "COMP", "PART"] : new[] { line.Sku! }).ToList();
        var items = random.Next(4) == 0
            ? null
            : skus.Where(_ => random.Next(2) == 0)
                .Select(sku => new FulfilmentShippedItem { Sku = sku, QuantityShipped = random.Next(1, 4) })
                .ToList();
        var id = $"P{++_nextParcel}";
        Log(order.Id, $"provider sends {id}: {(items == null ? "everything" : string.Join(",", items.Select(i => $"{i.Sku}x{i.QuantityShipped}")))}");
        await Fulfilment.ProcessShipmentUpdateAsync(CreateUpdate(order.Id, id, items));
    }

    private FulfilmentShipmentUpdate CreateUpdate(Guid orderId, string parcelId, IReadOnlyList<FulfilmentShippedItem>? items) => new()
    {
        ProviderReference = _references[orderId],
        ProviderShipmentId = parcelId,
        ShippedDate = DateTime.UtcNow,
        Items = items?.ToList(),
        ProviderConfigurationId = _configurationId,
        ProviderKey = "shipbob"
    };

    private async Task ReportStatusAsync(Guid orderId, OrderStatus status)
    {
        Log(orderId, $"provider says {status}");
        await Fulfilment.ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
        {
            ProviderReference = _references[orderId],
            ProviderStatus = status.ToString(),
            MappedStatus = status,
            StatusDate = DateTime.UtcNow,
            ProviderConfigurationId = _configurationId,
            ProviderKey = "shipbob"
        });
    }

    private async Task SetStatusAsync(Guid orderId, OrderStatus status)
    {
        var result = await Invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = orderId, NewStatus = status });
        Log(orderId, $"staff set {status}: {result.Success}");
    }

    private async Task AssertAddsUpAsync(int seed)
    {
        await using var db = _fixture.CreateDbContext();
        var orders = await db.Orders.AsNoTracking().Include(o => o.LineItems).Include(o => o.Shipments).AsSplitQuery().ToListAsync();
        var goods = await OrderGoods.LoadAsync(db, orders, CancellationToken.None);
        foreach (var row in await db.ProductWarehouses.AsNoTracking().Where(pw => pw.TrackStock).ToListAsync())
        {
            var (stock, others) = _start[row.ProductId];
            var ofProduct = orders
                .SelectMany(order => goods[order.Id].All.Values.Select(good => (order.Status, Good: good)))
                .Where(x => x.Good.ProductId == row.ProductId)
                .ToList();
            var expected = (
                stock - ofProduct.Sum(x => x.Good.Taken),
                others + ofProduct.Where(x => x.Status != OrderStatus.Cancelled).Sum(x => x.Good.Reserved));
            (row.Stock, row.ReservedStock).ShouldBe(expected, Describe(seed));
            row.Stock.ShouldBeGreaterThanOrEqualTo(row.ReservedStock, Describe(seed));
        }
    }

    private async Task<Order> LoadAsync(Guid orderId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Orders.AsNoTracking().Include(o => o.LineItems).Include(o => o.Shipments).AsSplitQuery().SingleAsync(o => o.Id == orderId);
    }

    private void Log(Guid orderId, string text) => _log.Add($"{_references[orderId]} {text}");

    private string Describe(int seed) => $"seed {seed}:\n{string.Join("\n", _log)}";

    private IFulfilmentService Fulfilment => _fixture.GetService<IFulfilmentService>();

    private IShipmentService Shipments => _fixture.GetService<IShipmentService>();

    private IInvoiceService Invoices => _fixture.GetService<IInvoiceService>();
}
