using System.Text.Json;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// CC-2: once a shipment write scope has committed, stock allocation / restoration / "unallocated" markers
/// must run on <see cref="CancellationToken.None"/>, isolated per line, so an aborted HTTP request can never
/// leave a shipment whose stock state and markers disagree.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditShipmentPostCommitTests : IClassFixture<ServiceTestFixture>
{
    private const int InitialStock = 20;
    private const int QuantityA = 2;
    private const int QuantityB = 3;

    private readonly ServiceTestFixture _fixture;

    public PostAuditShipmentPostCommitTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task CC2_CreateShipment_WhenPostCommitAllocationThrowsOperationCanceled_MarksLineUnallocatedAndCancelNeverRestoresIt()
    {
        var seed = await SeedTwoLineOrderAsync(OrderStatus.ReadyToFulfill);
        List<CancellationToken> postCommitTokens = [];
        var inventory = CreateInventoryMockFailingProductA(seed, postCommitTokens);
        var service = CreateShipmentService(inventory.Object);
        using var requestCts = new CancellationTokenSource();

        CrudResult<Shipment>? created = null;
        var createException = await Record.ExceptionAsync(async () =>
            created = await service.CreateShipmentAsync(
                new CreateShipmentParameters
                {
                    OrderId = seed.Order.Id,
                    LineItems = new Dictionary<Guid, int>
                    {
                        [seed.LineA.Id] = QuantityA,
                        [seed.LineB.Id] = QuantityB
                    }
                },
                requestCts.Token));

        createException.ShouldBeNull("a post-commit allocation failure must not surface after the shipment is committed");
        created.ShouldNotBeNull();
        created!.ResultObject.ShouldNotBeNull();

        // The failed line is isolated: the other line is still allocated.
        inventory.Verify(
            i => i.AllocateStockAsync(seed.ProductB.Id, seed.Warehouse.Id, QuantityB, It.IsAny<CancellationToken>()),
            Times.Once);

        var persisted = await LoadSingleShipmentAsync(seed.Order.Id);
        ReadUnallocatedLineIds(persisted).ShouldBe([seed.LineA.Id]);

        var cancelled = await service.UpdateShipmentStatusAsync(
            new UpdateShipmentStatusParameters
            {
                ShipmentId = persisted.Id,
                NewStatus = ShipmentStatus.Cancelled
            },
            requestCts.Token);
        cancelled.Success.ShouldBeTrue();

        // Stock that was never deducted must never be handed back.
        inventory.Verify(
            i => i.RestoreAllocationToReservationAsync(seed.ProductA.Id, It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
        inventory.Verify(
            i => i.RestoreAllocationToReservationAsync(seed.ProductB.Id, seed.Warehouse.Id, QuantityB, It.IsAny<CancellationToken>()),
            Times.Once);

        postCommitTokens.Count.ShouldBe(3);
        postCommitTokens.ShouldAllBe(token => !token.CanBeCanceled);
    }

    [Fact]
    public async Task CC2_CreateShipment_WhenRequestAbortsDuringPostCommitAllocation_StillAllocatesEveryLine()
    {
        var seed = await SeedTwoLineOrderAsync(OrderStatus.ReadyToFulfill);
        using var requestCts = new CancellationTokenSource();
        var inventory = CreateAbortingInventory(requestCts, nameof(IInventoryService.AllocateStockAsync));
        var service = CreateShipmentService(inventory);

        var exception = await Record.ExceptionAsync(() => service.CreateShipmentAsync(
            new CreateShipmentParameters
            {
                OrderId = seed.Order.Id,
                LineItems = new Dictionary<Guid, int>
                {
                    [seed.LineA.Id] = QuantityA,
                    [seed.LineB.Id] = QuantityB
                }
            },
            requestCts.Token));

        requestCts.IsCancellationRequested.ShouldBeTrue();
        exception.ShouldBeNull("the request token must not reach post-commit stock allocation");

        await AssertStockAsync(seed.ProductA, seed.Warehouse, InitialStock - QuantityA, 0);
        await AssertStockAsync(seed.ProductB, seed.Warehouse, InitialStock - QuantityB, 0);
        var persisted = await LoadSingleShipmentAsync(seed.Order.Id);
        persisted.ExtendedData.ShouldNotContainKey(ShipmentService.UnallocatedLineItemIdsExtendedDataKey);
    }

    [Fact]
    public async Task CC2_CancelShipment_WhenRequestAbortsDuringPostCommitRestore_StillRestoresEveryLine()
    {
        var seed = await SeedTwoLineOrderAsync(OrderStatus.ReadyToFulfill);
        var shipmentId = await CreateAllocatedShipmentAsync(seed);
        using var requestCts = new CancellationTokenSource();
        var inventory = CreateAbortingInventory(requestCts, nameof(IInventoryService.RestoreAllocationToReservationAsync));
        var service = CreateShipmentService(inventory);

        var exception = await Record.ExceptionAsync(() => service.UpdateShipmentStatusAsync(
            new UpdateShipmentStatusParameters
            {
                ShipmentId = shipmentId,
                NewStatus = ShipmentStatus.Cancelled
            },
            requestCts.Token));

        requestCts.IsCancellationRequested.ShouldBeTrue();
        exception.ShouldBeNull("the shipment is already Cancelled, so its stock must be returned regardless of the request");

        (await LoadSingleShipmentAsync(seed.Order.Id)).Status.ShouldBe(ShipmentStatus.Cancelled);
        await AssertStockAsync(seed.ProductA, seed.Warehouse, InitialStock, QuantityA);
        await AssertStockAsync(seed.ProductB, seed.Warehouse, InitialStock, QuantityB);
    }

    [Fact]
    public async Task CC2_DeleteShipment_WhenRequestAbortsDuringPostCommitRestore_StillRestoresEveryLine()
    {
        var seed = await SeedTwoLineOrderAsync(OrderStatus.ReadyToFulfill);
        var shipmentId = await CreateAllocatedShipmentAsync(seed);
        using var requestCts = new CancellationTokenSource();
        var inventory = CreateAbortingInventory(requestCts, nameof(IInventoryService.RestoreAllocationToReservationAsync));
        var service = CreateShipmentService(inventory);

        var deleted = false;
        var exception = await Record.ExceptionAsync(async () =>
            deleted = await service.DeleteShipmentAsync(shipmentId, requestCts.Token));

        requestCts.IsCancellationRequested.ShouldBeTrue();
        exception.ShouldBeNull("the shipment row is already deleted, so its stock must be returned regardless of the request");
        deleted.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Shipments.AsNoTracking().AnyAsync(s => s.Id == shipmentId)).ShouldBeFalse();
        await AssertStockAsync(seed.ProductA, seed.Warehouse, InitialStock, QuantityA);
        await AssertStockAsync(seed.ProductB, seed.Warehouse, InitialStock, QuantityB);
    }

    [Fact]
    public async Task CC2_CreateShipmentsFromOrder_WhenPostCommitAllocationThrowsOperationCanceled_MarksLineUnallocatedAndStillAllocatesTheRest()
    {
        var seed = await SeedTwoLineOrderAsync(OrderStatus.ReadyToFulfill);
        List<CancellationToken> postCommitTokens = [];
        var inventory = CreateInventoryMockFailingProductA(seed, postCommitTokens);
        var service = CreateShipmentService(inventory.Object);
        using var requestCts = new CancellationTokenSource();

        List<Shipment>? shipments = null;
        var exception = await Record.ExceptionAsync(async () =>
            shipments = await service.CreateShipmentsFromOrderAsync(
                new CreateShipmentsParameters { OrderId = seed.Order.Id },
                requestCts.Token));

        exception.ShouldBeNull("a post-commit allocation failure must not surface after the shipments are committed");
        shipments.ShouldNotBeNull();
        shipments!.Count.ShouldBe(1);

        inventory.Verify(
            i => i.AllocateStockAsync(seed.ProductB.Id, seed.Warehouse.Id, QuantityB, It.IsAny<CancellationToken>()),
            Times.Once);

        var persisted = await LoadSingleShipmentAsync(seed.Order.Id);
        ReadUnallocatedLineIds(persisted).ShouldBe([seed.LineA.Id]);

        postCommitTokens.Count.ShouldBe(2);
        postCommitTokens.ShouldAllBe(token => !token.CanBeCanceled);
    }

    [Fact]
    public async Task CC2_ProcessShipmentUpdate_WhenPostCommitAllocationThrowsOperationCanceled_MarksLineUnallocatedOnWebhookShipment()
    {
        var seed = await SeedTwoLineOrderAsync(OrderStatus.Processing, providerReference: "3PL-CC2-SHIP");
        List<CancellationToken> postCommitTokens = [];
        var inventory = CreateInventoryMockFailingProductA(seed, postCommitTokens);
        var service = CreateFulfilmentService(inventory.Object);
        using var requestCts = new CancellationTokenSource();

        CrudResult<Shipment>? processed = null;
        var exception = await Record.ExceptionAsync(async () =>
            processed = await service.ProcessShipmentUpdateAsync(
                new FulfilmentShipmentUpdate
                {
                    ProviderReference = "3PL-CC2-SHIP",
                    ProviderShipmentId = "CC2-SHIP-1",
                    TrackingNumber = "TRK-CC2",
                    Carrier = "DHL"
                },
                requestCts.Token));

        exception.ShouldBeNull("a post-commit allocation failure must not surface after the webhook shipment is committed");
        processed.ShouldNotBeNull();
        processed!.ResultObject.ShouldNotBeNull();

        inventory.Verify(
            i => i.AllocateStockAsync(seed.ProductB.Id, seed.Warehouse.Id, QuantityB, It.IsAny<CancellationToken>()),
            Times.Once);

        var persisted = await LoadSingleShipmentAsync(seed.Order.Id);
        ReadUnallocatedLineIds(persisted).ShouldBe([seed.LineA.Id]);

        postCommitTokens.Count.ShouldBe(2);
        postCommitTokens.ShouldAllBe(token => !token.CanBeCanceled);
    }

    [Fact]
    public async Task CC2_ProcessStatusUpdate_Shipped_WhenRequestAbortsDuringPostCommitAllocation_StillAllocatesEveryLine()
    {
        var seed = await SeedTwoLineOrderAsync(OrderStatus.Processing, providerReference: "3PL-CC2-STATUS");
        using var requestCts = new CancellationTokenSource();
        var inventory = CreateAbortingInventory(requestCts, nameof(IInventoryService.AllocateStockAsync));
        var service = CreateFulfilmentService(inventory);

        var exception = await Record.ExceptionAsync(() => service.ProcessStatusUpdateAsync(
            new FulfilmentStatusUpdate
            {
                ProviderReference = "3PL-CC2-STATUS",
                ProviderStatus = "shipped",
                MappedStatus = OrderStatus.Shipped
            },
            requestCts.Token));

        requestCts.IsCancellationRequested.ShouldBeTrue();
        exception.ShouldBeNull("the order is already committed as Shipped, so its reservations must be allocated regardless of the request");

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Id == seed.Order.Id)).Status.ShouldBe(OrderStatus.Shipped);
        await AssertStockAsync(seed.ProductA, seed.Warehouse, InitialStock - QuantityA, 0);
        await AssertStockAsync(seed.ProductB, seed.Warehouse, InitialStock - QuantityB, 0);
    }

    [Fact]
    public async Task CC2_ProcessStatusUpdate_Cancelled_WhenRequestAbortsDuringPostCommitRelease_StillReleasesEveryLine()
    {
        var seed = await SeedTwoLineOrderAsync(OrderStatus.Processing, providerReference: "3PL-CC2-CANCEL");
        using var requestCts = new CancellationTokenSource();
        var inventory = CreateAbortingInventory(requestCts, nameof(IInventoryService.ReleaseReservationAsync));
        var service = CreateFulfilmentService(inventory);

        var exception = await Record.ExceptionAsync(() => service.ProcessStatusUpdateAsync(
            new FulfilmentStatusUpdate
            {
                ProviderReference = "3PL-CC2-CANCEL",
                ProviderStatus = "cancelled",
                MappedStatus = OrderStatus.Cancelled
            },
            requestCts.Token));

        requestCts.IsCancellationRequested.ShouldBeTrue();
        exception.ShouldBeNull("the order is already committed as Cancelled, so its reservations must be released regardless of the request");

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Id == seed.Order.Id)).Status.ShouldBe(OrderStatus.Cancelled);
        await AssertStockAsync(seed.ProductA, seed.Warehouse, InitialStock, 0);
        await AssertStockAsync(seed.ProductB, seed.Warehouse, InitialStock, 0);
    }

    private static Mock<IInventoryService> CreateInventoryMockFailingProductA(SeededOrder seed, List<CancellationToken> postCommitTokens)
    {
        var inventory = new Mock<IInventoryService>();
        inventory
            .Setup(i => i.AllocateStockAsync(seed.ProductA.Id, seed.Warehouse.Id, QuantityA, It.IsAny<CancellationToken>()))
            .Returns((Guid _, Guid _, int _, CancellationToken token) =>
            {
                postCommitTokens.Add(token);
                return Task.FromException<CrudResult<bool>>(
                    new OperationCanceledException("Simulated cancellation inside post-commit stock allocation"));
            });
        inventory
            .Setup(i => i.AllocateStockAsync(seed.ProductB.Id, seed.Warehouse.Id, QuantityB, It.IsAny<CancellationToken>()))
            .Returns((Guid _, Guid _, int _, CancellationToken token) =>
            {
                postCommitTokens.Add(token);
                return Task.FromResult(new CrudResult<bool> { ResultObject = true });
            });
        inventory
            .Setup(i => i.RestoreAllocationToReservationAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, Guid _, int _, CancellationToken token) =>
            {
                postCommitTokens.Add(token);
                return Task.FromResult(new CrudResult<bool> { ResultObject = true });
            });
        return inventory;
    }

    private PostAuditRequestAbortingInventoryService CreateAbortingInventory(CancellationTokenSource requestCts, string abortInsideOperation) =>
        new(_fixture.GetService<IInventoryService>())
        {
            BeforeCall = operation =>
            {
                if (operation == abortInsideOperation)
                {
                    requestCts.Cancel();
                }
            }
        };

    private ShipmentService CreateShipmentService(IInventoryService inventoryService) =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            inventoryService,
            _fixture.GetService<IOrderStatusHandler>(),
            _fixture.GetService<IProductService>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            new ShipmentFactory(),
            NullLogger<ShipmentService>.Instance);

    private FulfilmentService CreateFulfilmentService(IInventoryService inventoryService) =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new Mock<IFulfilmentProviderManager>().Object,
            new ShipmentFactory(),
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentService>.Instance,
            inventoryService,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IOrderStatusHandler>());

    private async Task<Guid> CreateAllocatedShipmentAsync(SeededOrder seed)
    {
        var created = await CreateShipmentService(_fixture.GetService<IInventoryService>()).CreateShipmentAsync(
            new CreateShipmentParameters
            {
                OrderId = seed.Order.Id,
                LineItems = new Dictionary<Guid, int>
                {
                    [seed.LineA.Id] = QuantityA,
                    [seed.LineB.Id] = QuantityB
                }
            });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));

        await AssertStockAsync(seed.ProductA, seed.Warehouse, InitialStock - QuantityA, 0);
        await AssertStockAsync(seed.ProductB, seed.Warehouse, InitialStock - QuantityB, 0);
        return created.ResultObject!.Id;
    }

    private async Task<SeededOrder> SeedTwoLineOrderAsync(OrderStatus status, string? providerReference = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("CC2 WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Simple", "simple");
        var rootA = builder.CreateProductRoot("CC2 Root A", taxGroup, productType);
        var productA = builder.CreateProduct("CC2 Product A", rootA, 10m);
        var rootB = builder.CreateProductRoot("CC2 Root B", taxGroup, productType);
        var productB = builder.CreateProduct("CC2 Product B", rootB, 10m);
        builder.AddWarehouseToProductRoot(rootA, warehouse);
        builder.AddWarehouseToProductRoot(rootB, warehouse);
        builder.CreateProductWarehouse(productA, warehouse, stock: InitialStock, trackStock: true, reservedStock: 0);
        builder.CreateProductWarehouse(productB, warehouse, stock: InitialStock, trackStock: true, reservedStock: 0);

        var invoice = builder.CreateInvoice(total: 50m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, status);
        order.FulfilmentProviderReference = providerReference;
        var lineA = builder.CreateLineItem(order, productA, quantity: QuantityA, amount: 10m);
        var lineB = builder.CreateLineItem(order, productB, quantity: QuantityB, amount: 10m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var inventoryService = _fixture.GetService<IInventoryService>();
        (await inventoryService.ReserveStockAsync(productA.Id, warehouse.Id, QuantityA)).ResultObject.ShouldBeTrue();
        (await inventoryService.ReserveStockAsync(productB.Id, warehouse.Id, QuantityB)).ResultObject.ShouldBeTrue();

        return new SeededOrder(order, lineA, lineB, productA, productB, warehouse);
    }

    private async Task<Shipment> LoadSingleShipmentAsync(Guid orderId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _fixture.DbContext.Shipments.AsNoTracking().SingleAsync(s => s.OrderId == orderId);
    }

    private static HashSet<Guid> ReadUnallocatedLineIds(Shipment shipment)
    {
        shipment.ExtendedData.ShouldContainKey(ShipmentService.UnallocatedLineItemIdsExtendedDataKey);
        var json = shipment.ExtendedData[ShipmentService.UnallocatedLineItemIdsExtendedDataKey].UnwrapJsonElement()?.ToString();
        json.ShouldNotBeNullOrWhiteSpace();
        return JsonSerializer.Deserialize<HashSet<Guid>>(json!) ?? [];
    }

    private async Task AssertStockAsync(Product product, Warehouse warehouse, int expectedStock, int expectedReserved)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var row = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .SingleAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == warehouse.Id);
        row.Stock.ShouldBe(expectedStock, $"Stock of {product.Name}");
        row.ReservedStock.ShouldBe(expectedReserved, $"ReservedStock of {product.Name}");
    }

    private sealed record SeededOrder(
        Order Order,
        LineItem LineA,
        LineItem LineB,
        Product ProductA,
        Product ProductB,
        Warehouse Warehouse);
}
