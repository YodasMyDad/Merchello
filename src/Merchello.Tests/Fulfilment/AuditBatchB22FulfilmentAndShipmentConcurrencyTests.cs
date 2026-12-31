using System.Data.Common;
using System.Reflection;
using System.Security.Claims;
using Merchello.Authorization;
using Merchello.Controllers;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Dtos;
using Merchello.Core.Fulfilment.Handlers;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Notifications.Warehouse;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Warehouses.Factories;
using Merchello.Core.Warehouses.Services;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Testing.Host;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Fulfilment;

[Collection("Integration Tests")]
public class AuditBatchB22FulfilmentAndShipmentConcurrencyTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB22FulfilmentAndShipmentConcurrencyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task S08_03_SubmitOrderAsync_RejectsCancelledOnHoldAndCancelledInvoice_AndRetryQueueExcludesCancelledInvoices()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var builder = _fixture.CreateDataBuilder();
        var config = builder.CreateFulfilmentProviderConfiguration(providerKey: "shipbob", displayName: "ShipBob", isEnabled: true);
        var warehouse = builder.CreateWarehouse("3PL WH", "GB");
        warehouse.FulfilmentProviderConfigurationId = config.Id;
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var product = builder.CreateProduct("Widget");

        // Order 1: Cancelled
        var inv1 = builder.CreateInvoice(total: 25m);
        var cancelledOrder = builder.CreateOrder(inv1, warehouse, shippingOption, OrderStatus.Cancelled);
        builder.CreateLineItem(cancelledOrder, product, quantity: 1, amount: 25m);

        // Order 2: OnHold
        var inv2 = builder.CreateInvoice(total: 25m);
        var onHoldOrder = builder.CreateOrder(inv2, warehouse, shippingOption, OrderStatus.OnHold);
        builder.CreateLineItem(onHoldOrder, product, quantity: 1, amount: 25m);

        // Order 3: ReadyToFulfill on a cancelled invoice
        var inv3 = builder.CreateInvoice(total: 25m);
        inv3.IsCancelled = true;
        var cancelledInvOrder = builder.CreateOrder(inv3, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        builder.CreateLineItem(cancelledInvOrder, product, quantity: 1, amount: 25m);

        // Order 4: Failed submission on a cancelled invoice (should be excluded from retry queue)
        var inv4 = builder.CreateInvoice(total: 25m);
        inv4.IsCancelled = true;
        var retryCancelledInvOrder = builder.CreateOrder(inv4, warehouse, shippingOption, OrderStatus.Processing);
        retryCancelledInvOrder.FulfilmentProviderConfigurationId = config.Id;
        retryCancelledInvOrder.FulfilmentErrorMessage = "Transient timeout";
        retryCancelledInvOrder.FulfilmentRetryCount = 1;
        retryCancelledInvOrder.DateUpdated = DateTime.UtcNow.AddHours(-2);
        builder.CreateLineItem(retryCancelledInvOrder, product, quantity: 1, amount: 25m);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var providerMock = new Mock<IFulfilmentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new FulfilmentProviderMetadata
        {
            Key = "shipbob",
            DisplayName = "ShipBob",
            SupportsOrderSubmission = true,
            SupportsOrderCancellation = true
        });
        var providerManagerMock = new Mock<IFulfilmentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetConfiguredProviderAsync(config.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(providerMock.Object, config));

        var service = new FulfilmentService(
            scopeProvider,
            providerManagerMock.Object,
            new ShipmentFactory(),
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentService>.Instance);

        var res1 = await service.SubmitOrderAsync(cancelledOrder.Id);
        res1.Success.ShouldBeFalse();

        var res2 = await service.SubmitOrderAsync(onHoldOrder.Id);
        res2.Success.ShouldBeFalse();

        var res3 = await service.SubmitOrderAsync(cancelledInvOrder.Id);
        res3.Success.ShouldBeFalse();

        providerMock.Verify(p => p.SubmitOrderAsync(It.IsAny<FulfilmentOrderRequest>(), It.IsAny<CancellationToken>()), Times.Never);

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.FindAsync(cancelledOrder.Id))!.Status.ShouldBe(OrderStatus.Cancelled);
        (await _fixture.DbContext.Orders.FindAsync(onHoldOrder.Id))!.Status.ShouldBe(OrderStatus.OnHold);
        (await _fixture.DbContext.Orders.FindAsync(cancelledInvOrder.Id))!.Status.ShouldBe(OrderStatus.ReadyToFulfill);

        var readyForRetry = await service.GetOrdersReadyForRetryAsync();
        readyForRetry.ShouldNotContain(o => o.Id == retryCancelledInvOrder.Id);
    }

    [Fact]
    public async Task S08_03_SubmitOrderAsync_CancelsAt3Pl_WhenOrderCancelledInFlight()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var builder = _fixture.CreateDataBuilder();
        var config = builder.CreateFulfilmentProviderConfiguration(providerKey: "shipbob", displayName: "ShipBob", isEnabled: true);
        var warehouse = builder.CreateWarehouse("3PL WH", "GB");
        warehouse.FulfilmentProviderConfigurationId = config.Id;
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var product = builder.CreateProduct("Widget");
        var invoice = builder.CreateInvoice(total: 40m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        builder.CreateLineItem(order, product, quantity: 1, amount: 40m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var cancelledReferences = new List<string>();
        var providerMock = new Mock<IFulfilmentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new FulfilmentProviderMetadata
        {
            Key = "shipbob",
            DisplayName = "ShipBob",
            SupportsOrderSubmission = true,
            SupportsOrderCancellation = true
        });
        providerMock
            .Setup(p => p.SubmitOrderAsync(It.IsAny<FulfilmentOrderRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (FulfilmentOrderRequest _, CancellationToken _) =>
            {
                // Simulate admin cancelling the order mid-flight while 3PL HTTP request is executing
                using var cancelScope = scopeProvider.CreateScope();
                await cancelScope.ExecuteWithContextAsync<int>(async db =>
                    await db.Orders
                        .Where(o => o.Id == order.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, OrderStatus.Cancelled)));
                cancelScope.Complete();

                return FulfilmentOrderResult.Succeeded("3PL-INFLIGHT-99");
            });
        providerMock
            .Setup(p => p.CancelOrderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((reference, _) => cancelledReferences.Add(reference))
            .ReturnsAsync(FulfilmentCancelResult.Succeeded());

        var providerManagerMock = new Mock<IFulfilmentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetConfiguredProviderAsync(config.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(providerMock.Object, config));

        var service = new FulfilmentService(
            scopeProvider,
            providerManagerMock.Object,
            new ShipmentFactory(),
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentService>.Instance);

        var submitResult = await service.SubmitOrderAsync(order.Id);

        submitResult.Success.ShouldBeFalse();
        cancelledReferences.ShouldContain("3PL-INFLIGHT-99");

        _fixture.DbContext.ChangeTracker.Clear();
        var persistedOrder = await _fixture.DbContext.Orders.FindAsync(order.Id);
        persistedOrder!.Status.ShouldBe(OrderStatus.Cancelled);
        persistedOrder.FulfilmentProviderReference.ShouldBe("3PL-INFLIGHT-99");
    }

    [Fact]
    public async Task S08_03_FulfilmentSubmissionService_RetryAllowsStaleClaim_AndSkipsFailureNotificationOnBenignSkip()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var paymentService = _fixture.GetService<IPaymentService>();
        var warehouseService = _fixture.GetService<IWarehouseService>();
        var builder = _fixture.CreateDataBuilder();
        var config = builder.CreateFulfilmentProviderConfiguration(providerKey: "shipbob", displayName: "ShipBob", isEnabled: true);
        var warehouse = builder.CreateWarehouse("3PL WH", "GB");
        warehouse.FulfilmentProviderConfigurationId = config.Id;
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var product = builder.CreateProduct("Widget");

        // Stale in-flight Processing claim (> 15 min old, no reference, no error)
        var invoice = builder.CreateInvoice(total: 50m);
        var staleOrder = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Processing);
        staleOrder.FulfilmentProviderConfigurationId = config.Id;
        staleOrder.DateUpdated = DateTime.UtcNow.AddMinutes(-30);
        builder.CreateLineItem(staleOrder, product, quantity: 1, amount: 50m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var publishedNotifications = new List<INotification>();
        var notificationPublisherMock = new Mock<IMerchelloNotificationPublisher>();
        notificationPublisherMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<ICancelableNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        notificationPublisherMock
            .Setup(p => p.PublishAsync(It.IsAny<INotification>(), It.IsAny<CancellationToken>()))
            .Callback<INotification, CancellationToken>((n, _) => publishedNotifications.Add(n))
            .Returns(Task.CompletedTask);

        // Simulate benign warning-only skip from FulfilmentService.SubmitOrderAsync (concurrent claim in progress)
        var warningSkip = new CrudResult<Order> { ResultObject = staleOrder };
        warningSkip.AddWarningMessage("Order submission is already in progress.");

        var fulfilmentServiceMock = new Mock<IFulfilmentService>();
        fulfilmentServiceMock
            .Setup(s => s.ResolveProviderForWarehouseAsync(warehouse.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);
        fulfilmentServiceMock
            .Setup(s => s.RetrySubmissionAsync(staleOrder.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(warningSkip);

        var submissionService = new FulfilmentSubmissionService(
            scopeProvider,
            fulfilmentServiceMock.Object,
            paymentService,
            warehouseService,
            notificationPublisherMock.Object,
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentSubmissionService>.Instance);

        var retryResult = await submissionService.RetryOrderAsync(staleOrder.Id);

        retryResult.Success.ShouldBeTrue();
        fulfilmentServiceMock.Verify(s => s.RetrySubmissionAsync(staleOrder.Id, It.IsAny<CancellationToken>()), Times.Once);
        publishedNotifications.OfType<FulfilmentSubmissionAttemptFailedNotification>().ShouldBeEmpty();
        publishedNotifications.OfType<FulfilmentSubmittedNotification>().ShouldBeEmpty();
    }

    [Fact]
    public async Task S08_04_ShipmentService_ConcurrentCancelAndDelete_RestoresStockExactlyOnce()
    {
        _fixture.ResetDatabase();

        var shipmentService = _fixture.GetService<IShipmentService>();
        var inventoryService = _fixture.GetService<IInventoryService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Simple", "simple");
        var root = builder.CreateProductRoot("Gadget Root", taxGroup, productType);
        var product = builder.CreateProduct("Gadget", root, 20m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 20, trackStock: true, reservedStock: 0);

        var invoice = builder.CreateInvoice(total: 200m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        var lineItem = builder.CreateLineItem(order, product, quantity: 10, amount: 20m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await inventoryService.ReserveStockAsync(product.Id, warehouse.Id, 10)).ResultObject.ShouldBeTrue();

        var created = await shipmentService.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order.Id,
            LineItems = new Dictionary<Guid, int> { [lineItem.Id] = 10 }
        });
        created.Success.ShouldBeTrue();
        var shipmentId = created.ResultObject!.Id;

        _fixture.DbContext.ChangeTracker.Clear();
        var afterAllocate = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == warehouse.Id);
        afterAllocate.Stock.ShouldBe(10);
        afterAllocate.ReservedStock.ShouldBe(0);

        // Two tasks started back-to-back never interleave here (SQLite completes synchronously and the harness
        // serialises scopes), so place the competing delete deterministically in the cancel's real race window:
        // after its read phase, inside the cancelable notification that runs outside any scope.
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        ShipmentService? racingService = null;
        var competingDeleteCommitted = false;
        bool? scopeHeldWhenDeleteRan = null;
        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<ShipmentStatusChangingNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async (ShipmentStatusChangingNotification _, CancellationToken ct) =>
            {
                if (!competingDeleteCommitted)
                {
                    competingDeleteCommitted = true;
                    scopeHeldWhenDeleteRan = TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider);
                    (await racingService!.DeleteShipmentAsync(shipmentId, ct)).ShouldBeTrue();
                }

                return false;
            });
        racingService = new ShipmentService(
            scopeProvider,
            inventoryService,
            _fixture.GetService<IOrderStatusHandler>(),
            _fixture.GetService<IProductService>(),
            publisherMock.Object,
            new ShipmentFactory(),
            NullLogger<ShipmentService>.Instance);

        var cancelAfterDelete = await racingService.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
        {
            ShipmentId = shipmentId,
            NewStatus = ShipmentStatus.Cancelled
        });

        competingDeleteCommitted.ShouldBeTrue();
        scopeHeldWhenDeleteRan.ShouldBe(false, "The competing delete must commit independently, not nest into the cancel's scope.");
        cancelAfterDelete.Success.ShouldBeFalse("The cancel's write phase must re-read the shipment and find it deleted.");

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Shipments.AnyAsync(s => s.Id == shipmentId)).ShouldBeFalse();
        var afterRace = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == warehouse.Id);
        afterRace.Stock.ShouldBe(20); // Restored +10 ONCE (by the delete), never +20
        afterRace.ReservedStock.ShouldBe(10);

        // Race 2: the status flips to Cancelled between the cancel's in-scope re-read and its SQL claim. That window
        // sits inside one transaction, so a command interceptor applies the competitor's flip on the same connection
        // just before the claim UPDATE runs (the uncompleted scope later rolls the flip back with it).
        // The delete returned the 10 units to the order's reservation, so a new shipment allocates them again.
        var second = await shipmentService.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order.Id,
            LineItems = new Dictionary<Guid, int> { [lineItem.Id] = 10 }
        });
        second.Success.ShouldBeTrue();
        var secondShipmentId = second.ResultObject!.Id;

        var claimRace = new CompetingShipmentCancelBeforeClaimInterceptor(secondShipmentId);
        var claimService = new ShipmentService(
            InterceptedScopeProviderFactory.Create(_fixture, claimRace),
            inventoryService,
            _fixture.GetService<IOrderStatusHandler>(),
            _fixture.GetService<IProductService>(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            new ShipmentFactory(),
            NullLogger<ShipmentService>.Instance);

        var lostClaim = await claimService.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
        {
            ShipmentId = secondShipmentId,
            NewStatus = ShipmentStatus.Cancelled
        });

        claimRace.Fired.ShouldBeTrue("The claim UPDATE was never reached, so the claimed == 0 branch was not exercised.");
        lostClaim.Success.ShouldBeTrue(lostClaim.Messages.FirstOrDefault()?.Message);

        _fixture.DbContext.ChangeTracker.Clear();
        var afterLostClaim = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == warehouse.Id);
        afterLostClaim.Stock.ShouldBe(10, "A cancel that lost the SQL claim must not restore the allocation the winner already restored.");
        afterLostClaim.ReservedStock.ShouldBe(0);
    }

    [Fact]
    public async Task S08_04_FulfilmentService_ConcurrentSameProviderShipmentId_QuantityCapping_AndUnallocatedMarker()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var inventoryService = _fixture.GetService<IInventoryService>();
        var statusHandler = _fixture.GetService<IOrderStatusHandler>();
        var notificationPublisher = _fixture.GetService<IMerchelloNotificationPublisher>();
        var shipmentService = _fixture.GetService<IShipmentService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("3PL WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Simple", "simple");
        var root = builder.CreateProductRoot("Cap Widget Root", taxGroup, productType);
        var product = builder.CreateProduct("Cap Widget", root, 10m);
        product.Sku = "CAP-SKU";
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 20, trackStock: true, reservedStock: 0);

        var invoice = builder.CreateInvoice(total: 30m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Processing);
        order.FulfilmentProviderReference = "3PL-CAP-1";
        builder.CreateLineItem(order, product, quantity: 3, amount: 10m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await inventoryService.ReserveStockAsync(product.Id, warehouse.Id, 3)).ResultObject.ShouldBeTrue();

        // A competing webhook inserts the same (OrderId, ProviderShipmentId) row after this call has read the order's
        // shipments but before its INSERT. That window sits inside one write scope, so a SaveChanges interceptor adds
        // the competitor's row to the same batch; the unique index must reject it and the service retry as an update.
        var competingInsert = new CompetingProviderShipmentInsertInterceptor("SAME-SHIP-1");
        var fulfilmentService = new FulfilmentService(
            InterceptedScopeProviderFactory.Create(_fixture, competingInsert),
            new Mock<IFulfilmentProviderManager>().Object,
            new ShipmentFactory(),
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentService>.Instance,
            inventoryService,
            notificationPublisher,
            statusHandler);

        // 1. Racing identical ProviderShipmentId webhooks (qty 2) -> single Shipment, single allocation
        var update = new FulfilmentShipmentUpdate
        {
            ProviderReference = "3PL-CAP-1",
            ProviderShipmentId = "SAME-SHIP-1",
            TrackingNumber = "TRK-SAME",
            Carrier = "DHL",
            ShippedDate = DateTime.UtcNow,
            Items = [new FulfilmentShippedItem { Sku = "CAP-SKU", QuantityShipped = 2 }]
        };

        var raced = await fulfilmentService.ProcessShipmentUpdateAsync(update);
        competingInsert.Fired.ShouldBeTrue("The competing insert never ran, so the unique-index retry branch was not exercised.");
        raced.Success.ShouldBeTrue(raced.Messages.FirstOrDefault()?.Message);

        // The duplicate delivery that arrives after the winner committed takes the update path
        var replay = await fulfilmentService.ProcessShipmentUpdateAsync(update);
        replay.Success.ShouldBeTrue(replay.Messages.FirstOrDefault()?.Message);

        _fixture.DbContext.ChangeTracker.Clear();
        var shipmentsAfterDup = await _fixture.DbContext.Shipments.Where(s => s.OrderId == order.Id).ToListAsync();
        shipmentsAfterDup.Count.ShouldBe(1);
        shipmentsAfterDup[0].ProviderShipmentId.ShouldBe("SAME-SHIP-1");

        var pwAfterFirst = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == warehouse.Id);
        pwAfterFirst.Stock.ShouldBe(18);
        pwAfterFirst.ReservedStock.ShouldBe(1);

        // 2. Over-reported webhook quantity (Pass 1 single-line SKU match reports qty 5 when only 1 remains) -> capped to 1
        var overQtyResult = await fulfilmentService.ProcessShipmentUpdateAsync(new FulfilmentShipmentUpdate
        {
            ProviderReference = "3PL-CAP-1",
            ProviderShipmentId = "CAP-SHIP-2",
            TrackingNumber = "TRK-CAP-2",
            Carrier = "DHL",
            ShippedDate = DateTime.UtcNow,
            Items = [new FulfilmentShippedItem { Sku = "CAP-SKU", QuantityShipped = 5 }]
        });
        overQtyResult.Success.ShouldBeTrue();
        overQtyResult.ResultObject!.LineItems.Single().Quantity.ShouldBe(1);

        // 3. Failed AllocateStockAsync marks UnallocatedLineItemIds so cancelling shipment never inflates stock
        var inv2 = builder.CreateInvoice(total: 10m);
        var order2 = builder.CreateOrder(inv2, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        var line2 = builder.CreateLineItem(order2, product, quantity: 1, amount: 10m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var failingInventoryMock = new Mock<IInventoryService>();
        var allocFailed = new CrudResult<bool> { ResultObject = false };
        allocFailed.AddErrorMessage("Simulated concurrent stock exhaustion");
        failingInventoryMock
            .Setup(i => i.AllocateStockAsync(product.Id, warehouse.Id, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(allocFailed);

        var customShipmentService = new ShipmentService(
            scopeProvider,
            failingInventoryMock.Object,
            statusHandler,
            _fixture.GetService<IProductService>(),
            notificationPublisher,
            new ShipmentFactory(),
            NullLogger<ShipmentService>.Instance);

        var unallocShip = await customShipmentService.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order2.Id,
            LineItems = new Dictionary<Guid, int> { [line2.Id] = 1 }
        });
        unallocShip.Success.ShouldBeTrue();
        unallocShip.ResultObject!.ExtendedData.ShouldContainKey(ShipmentService.UnallocatedLineItemIdsExtendedDataKey);

        // Cancel that shipment -> RestoreAllocationToReservationAsync must NOT be called
        await customShipmentService.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
        {
            ShipmentId = unallocShip.ResultObject.Id,
            NewStatus = ShipmentStatus.Cancelled
        });
        failingInventoryMock.Verify(
            i => i.RestoreAllocationToReservationAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task S08_05_PartialExplodedBundleCancellation_AndStatusUpdateReconciliation()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var inventoryService = _fixture.GetService<IInventoryService>();
        var shipmentService = _fixture.GetService<IShipmentService>();
        var statusHandler = _fixture.GetService<IOrderStatusHandler>();
        var notificationPublisher = _fixture.GetService<IMerchelloNotificationPublisher>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("3PL WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Bundle", "bundle");

        var compARoot = builder.CreateProductRoot("Comp A Root", taxGroup, productType);
        var compA = builder.CreateProduct("Comp A", compARoot, 10m);
        compA.Sku = "S0805-A";
        builder.AddWarehouseToProductRoot(compARoot, warehouse);
        builder.CreateProductWarehouse(compA, warehouse, stock: 10, trackStock: true, reservedStock: 0);

        var compBRoot = builder.CreateProductRoot("Comp B Root", taxGroup, productType);
        var compB = builder.CreateProduct("Comp B", compBRoot, 15m);
        compB.Sku = "S0805-B";
        builder.AddWarehouseToProductRoot(compBRoot, warehouse);
        builder.CreateProductWarehouse(compB, warehouse, stock: 10, trackStock: true, reservedStock: 0);

        var bundleRoot = builder.CreateProductRoot("Bundle Root", taxGroup, productType);
        var bundle = builder.CreateProduct("Bundle", bundleRoot, 35m);
        bundle.Sku = "S0805-BUNDLE";
        bundle.IsBundle = true;
        bundle.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        builder.AddWarehouseToProductRoot(bundleRoot, warehouse);
        builder.CreateProductWarehouse(bundle, warehouse, stock: 0, trackStock: false, reservedStock: 0);
        await builder.SaveChangesAsync();

        _fixture.DbContext.ProductBundleComponents.AddRange(
            new ProductBundleComponent { BundleProductId = bundle.Id, ComponentProductId = compA.Id, Quantity = 2, SortOrder = 0 },
            new ProductBundleComponent { BundleProductId = bundle.Id, ComponentProductId = compB.Id, Quantity = 1, SortOrder = 1 });
        await _fixture.DbContext.SaveChangesAsync();

        // Part A: Split exploded bundle shipments cancelled individually -> exact component restoration, 0 drift
        (await inventoryService.ReserveStockAsync(bundle.Id, warehouse.Id, 1)).ResultObject.ShouldBeTrue();
        var inv1 = builder.CreateInvoice(total: 35m);
        var order1 = builder.CreateOrder(inv1, warehouse, shippingOption, OrderStatus.Processing);
        order1.FulfilmentProviderReference = "3PL-SPLIT-1";
        builder.CreateLineItem(order1, bundle, quantity: 1, amount: 35m);

        // Part B: Preparing shipment cancelled by 3PL status update -> reverses preparing allocation & releases remainder
        var simpleRoot = builder.CreateProductRoot("Simple Root", taxGroup, productType);
        var simple = builder.CreateProduct("Simple", simpleRoot, 10m);
        simple.Sku = "S0805-SIMPLE";
        builder.AddWarehouseToProductRoot(simpleRoot, warehouse);
        builder.CreateProductWarehouse(simple, warehouse, stock: 10, trackStock: true, reservedStock: 0);

        var inv2 = builder.CreateInvoice(total: 30m);
        var order2 = builder.CreateOrder(inv2, warehouse, shippingOption, OrderStatus.Processing);
        order2.FulfilmentProviderReference = "3PL-CANCEL-PREP";
        var order2Line = builder.CreateLineItem(order2, simple, quantity: 3, amount: 10m);

        // Part C: Status-only Shipped transition (missed shipment webhook) -> allocates remaining physical reservations
        var inv3 = builder.CreateInvoice(total: 20m);
        var order3 = builder.CreateOrder(inv3, warehouse, shippingOption, OrderStatus.Processing);
        order3.FulfilmentProviderReference = "3PL-POLL-SHIPPED";
        builder.CreateLineItem(order3, simple, quantity: 2, amount: 10m);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await inventoryService.ReserveStockAsync(simple.Id, warehouse.Id, 5)).ResultObject.ShouldBeTrue(); // 3 for order2 + 2 for order3

        // Create Preparing shipment for 1 of 3 units on order2
        var prepShip = await shipmentService.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order2.Id,
            LineItems = new Dictionary<Guid, int> { [order2Line.Id] = 1 }
        });
        prepShip.Success.ShouldBeTrue();

        var fulfilmentService = new FulfilmentService(
            scopeProvider,
            new Mock<IFulfilmentProviderManager>().Object,
            new ShipmentFactory(),
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentService>.Instance,
            inventoryService,
            notificationPublisher,
            statusHandler);

        // Split exploded bundle: Ship1 = CompA x2, Ship2 = CompB x1
        var ship1 = (await fulfilmentService.ProcessShipmentUpdateAsync(new FulfilmentShipmentUpdate
        {
            ProviderReference = "3PL-SPLIT-1",
            ProviderShipmentId = "SPLIT-A",
            ShippedDate = DateTime.UtcNow,
            Items = [new FulfilmentShippedItem { Sku = "S0805-A", QuantityShipped = 2 }]
        })).ResultObject!;

        var ship2 = (await fulfilmentService.ProcessShipmentUpdateAsync(new FulfilmentShipmentUpdate
        {
            ProviderReference = "3PL-SPLIT-1",
            ProviderShipmentId = "SPLIT-B",
            ShippedDate = DateTime.UtcNow,
            Items = [new FulfilmentShippedItem { Sku = "S0805-B", QuantityShipped = 1 }]
        })).ResultObject!;

        // Cancel Ship1 -> ONLY CompA restored (+2 stock, +2 reserved); CompB still 9 stock / 0 reserved
        (await shipmentService.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
        {
            ShipmentId = ship1.Id,
            NewStatus = ShipmentStatus.Cancelled
        })).Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var compAAfter1 = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == compA.Id && pw.WarehouseId == warehouse.Id);
        var compBAfter1 = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == compB.Id && pw.WarehouseId == warehouse.Id);
        compAAfter1.Stock.ShouldBe(10);
        compAAfter1.ReservedStock.ShouldBe(2);
        compBAfter1.Stock.ShouldBe(9);
        compBAfter1.ReservedStock.ShouldBe(0);

        // Cancel Ship2 -> ONLY CompB restored (+1 stock, +1 reserved); CompA unchanged (exact 0 drift!)
        (await shipmentService.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
        {
            ShipmentId = ship2.Id,
            NewStatus = ShipmentStatus.Cancelled
        })).Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var compAAfter2 = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == compA.Id && pw.WarehouseId == warehouse.Id);
        var compBAfter2 = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == compB.Id && pw.WarehouseId == warehouse.Id);
        compAAfter2.Stock.ShouldBe(10);
        compAAfter2.ReservedStock.ShouldBe(2);
        compBAfter2.Stock.ShouldBe(10);
        compBAfter2.ReservedStock.ShouldBe(1);

        // Part B: 3PL status Cancelled reverses the 1 allocated Preparing unit AND releases the 2 remaining reserved units
        var cancelUpdate = await fulfilmentService.ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
        {
            ProviderReference = "3PL-CANCEL-PREP",
            ProviderStatus = "cancelled",
            MappedStatus = OrderStatus.Cancelled
        });
        cancelUpdate.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Shipments.FindAsync(prepShip.ResultObject!.Id))!.Status.ShouldBe(ShipmentStatus.Cancelled);
        var simpleAfterCancel = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == simple.Id && pw.WarehouseId == warehouse.Id);
        simpleAfterCancel.Stock.ShouldBe(10); // 1 reversed back from 9 -> 10
        simpleAfterCancel.ReservedStock.ShouldBe(2); // Only order3's 2 units remain reserved

        // Part C: Status-only Shipped transition allocates order3's 2 unshipped units
        var shippedUpdate = await fulfilmentService.ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
        {
            ProviderReference = "3PL-POLL-SHIPPED",
            ProviderStatus = "shipped",
            MappedStatus = OrderStatus.Shipped
        });
        shippedUpdate.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var simpleAfterPollShip = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == simple.Id && pw.WarehouseId == warehouse.Id);
        simpleAfterPollShip.Stock.ShouldBe(8);
        simpleAfterPollShip.ReservedStock.ShouldBe(0);
    }

    [Fact]
    public async Task S08_06_SecondaryStoreOverride_AutoShipmentHandlerAndInventorySync()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var shipmentService = _fixture.GetService<IShipmentService>();
        var notificationPublisher = _fixture.GetService<IMerchelloNotificationPublisher>();

        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b"
        })).ResultObject!;

        // Restrict Store B warehouses to only assigned W1 (not W2)
        await _fixture.DbContext.MerchelloStores
            .Where(s => s.Id == storeB.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RestrictWarehousesToAssigned, true));

        var builder = _fixture.CreateDataBuilder();
        var globalSupplierDirect = builder.CreateFulfilmentProviderConfiguration(providerKey: "supplier-direct", displayName: "Global SD", isEnabled: true);
        globalSupplierDirect.StoreId = null;
        var storeBSupplierDirect = builder.CreateFulfilmentProviderConfiguration(providerKey: "supplier-direct", displayName: "Store B SD", isEnabled: true);
        storeBSupplierDirect.StoreId = storeB.Id;

        var globalShipBob = builder.CreateFulfilmentProviderConfiguration(providerKey: "shipbob", displayName: "Global SB", isEnabled: true);
        globalShipBob.StoreId = null;
        var storeBShipBob = builder.CreateFulfilmentProviderConfiguration(providerKey: "shipbob", displayName: "Store B SB", isEnabled: true);
        storeBShipBob.StoreId = storeB.Id;

        var w1 = builder.CreateWarehouse("WH Allowed", "GB");
        w1.Code = "W1";
        w1.FulfilmentProviderConfigurationId = globalShipBob.Id; // Linked to GLOBAL config!

        var w2 = builder.CreateWarehouse("WH Restricted", "GB");
        w2.Code = "W2";
        w2.FulfilmentProviderConfigurationId = globalShipBob.Id;

        var wSd = builder.CreateWarehouse("WH SD", "GB");
        wSd.FulfilmentProviderConfigurationId = globalSupplierDirect.Id;

        var shippingOption = builder.CreateShippingOption("Standard", wSd);
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Simple", "simple");
        var root = builder.CreateProductRoot("Sync Root", taxGroup, productType);
        var product = builder.CreateProduct("Sync Widget", root, 15m);
        product.Sku = "SYNC-SKU";
        builder.AddWarehouseToProductRoot(root, w1);
        builder.AddWarehouseToProductRoot(root, w2);
        builder.AddWarehouseToProductRoot(root, wSd);
        builder.CreateProductWarehouse(product, w1, stock: 5, trackStock: true, reservedStock: 0);
        builder.CreateProductWarehouse(product, w2, stock: 5, trackStock: true, reservedStock: 0);
        builder.CreateProductWarehouse(product, wSd, stock: 5, trackStock: true, reservedStock: 0);

        var invoice = builder.CreateInvoice(total: 15m);
        invoice.StoreId = storeB.Id;
        var order = builder.CreateOrder(invoice, wSd, shippingOption, OrderStatus.Processing);
        order.StoreId = storeB.Id;
        order.FulfilmentProviderConfigurationId = storeBSupplierDirect.Id; // Store B override ID saved by FulfilmentService
        order.FulfilmentProviderReference = "SD-1001";
        builder.CreateLineItem(order, product, quantity: 1, amount: 15m);
        await builder.SaveChangesAsync();

        _fixture.DbContext.MerchelloStoreWarehouses.AddRange(
            new MerchelloStoreWarehouse { StoreId = storeB.Id, WarehouseId = w1.Id },
            new MerchelloStoreWarehouse { StoreId = storeB.Id, WarehouseId = wSd.Id });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. FulfilmentAutoShipmentHandler resolves Store B override even if notification carries Global config
        var sdProviderMock = new Mock<IFulfilmentProvider>();
        sdProviderMock.Setup(p => p.Metadata).Returns(new FulfilmentProviderMetadata
        {
            Key = "supplier-direct",
            DisplayName = "Supplier Direct",
            CreatesShipmentOnSubmission = true
        });
        var sdRegistered = new RegisteredFulfilmentProvider(sdProviderMock.Object, storeBSupplierDirect);

        var managerMock = new Mock<IFulfilmentProviderManager>();
        // Global ID returns null when Store B override shadows it
        managerMock.Setup(m => m.GetConfiguredProviderAsync(globalSupplierDirect.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync((RegisteredFulfilmentProvider?)null);
        managerMock.Setup(m => m.GetConfiguredProviderAsync(storeBSupplierDirect.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(sdRegistered);
        managerMock.Setup(m => m.GetProviderAsync("supplier-direct", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(sdRegistered);

        var autoHandler = new FulfilmentAutoShipmentHandler(
            scopeProvider,
            shipmentService,
            managerMock.Object,
            NullLogger<FulfilmentAutoShipmentHandler>.Instance,
            storeContext,
            multiStoreService);

        using (storeContext.BeginAllStoresScope())
        {
            await autoHandler.HandleAsync(new FulfilmentSubmittedNotification(order, globalSupplierDirect), CancellationToken.None);
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var autoShipments = await _fixture.DbContext.Shipments.Where(s => s.OrderId == order.Id).ToListAsync();
        autoShipments.Count.ShouldBe(1);
        autoShipments[0].Status.ShouldBe(ShipmentStatus.Preparing);

        // 2. FulfilmentSyncService.SyncInventoryAsync(storeBShipBob.Id) matches Global-linked W1 (allowed) and skips W2 (not assigned to Store B)
        var sbProviderMock = new Mock<IFulfilmentProvider>();
        sbProviderMock.Setup(p => p.Metadata).Returns(new FulfilmentProviderMetadata
        {
            Key = "shipbob",
            DisplayName = "ShipBob",
            SupportsInventorySync = true
        });
        sbProviderMock.Setup(p => p.GetInventoryLevelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new FulfilmentInventoryLevel { Sku = "SYNC-SKU", WarehouseCode = "W1", AvailableQuantity = 42 },
                new FulfilmentInventoryLevel { Sku = "SYNC-SKU", WarehouseCode = "W2", AvailableQuantity = 99 }
            ]);

        managerMock.Setup(m => m.GetConfiguredProviderAsync(storeBShipBob.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(sbProviderMock.Object, storeBShipBob));

        var syncService = new FulfilmentSyncService(
            scopeProvider,
            managerMock.Object,
            notificationPublisher,
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentSyncService>.Instance,
            new InventoryMovementFactory(),
            storeContext);

        var syncLog = await syncService.SyncInventoryAsync(storeBShipBob.Id);
        syncLog.Status.ShouldBe(FulfilmentSyncStatus.Completed);
        syncLog.ItemsSucceeded.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        var pw1 = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == w1.Id);
        var pw2 = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == w2.Id);
        pw1.Stock.ShouldBe(42);
        pw2.Stock.ShouldBe(5); // Untouched because W2 is not assigned to Store B
    }

    [Fact]
    public async Task S08_07_FulfilmentProvidersApiController_SimulateWebhook_RequiresOrdersFulfil()
    {
        var method = typeof(FulfilmentProvidersApiController).GetMethod(nameof(FulfilmentProvidersApiController.SimulateWebhook));
        method.ShouldNotBeNull();
        var policies = method!
            .GetCustomAttributes<AuthorizeAttribute>()
            .Select(a => a.Policy)
            .ToList();
        policies.ShouldContain(MerchelloAuthorizationPolicies.ProvidersManage);
        policies.ShouldContain(MerchelloAuthorizationPolicies.OrdersFulfil);

        var authMock = new Mock<IAuthorizationService>();
        authMock
            .Setup(a => a.AuthorizeAsync(
                It.IsAny<ClaimsPrincipal>(),
                It.IsAny<object?>(),
                MerchelloAuthorizationPolicies.OrdersFulfil))
            .ReturnsAsync(AuthorizationResult.Failed());

        var providerManagerMock = new Mock<IFulfilmentProviderManager>();
        var fulfilmentServiceMock = new Mock<IFulfilmentService>();
        var syncServiceMock = new Mock<IFulfilmentSyncService>();

        var controller = new FulfilmentProvidersApiController(
            providerManagerMock.Object,
            fulfilmentServiceMock.Object,
            syncServiceMock.Object,
            authorizationService: authMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity("BackOffice"))
                }
            }
        };

        var actionResult = await controller.SimulateWebhook(
            Guid.NewGuid(),
            new SimulateFulfilmentWebhookDto { EventType = "order.shipped", ProviderReference = "ORD-1" },
            CancellationToken.None);

        actionResult.ShouldBeOfType<ForbidResult>();
        fulfilmentServiceMock.Verify(s => s.ProcessStatusUpdateAsync(It.IsAny<FulfilmentStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
        fulfilmentServiceMock.Verify(s => s.ProcessShipmentUpdateAsync(It.IsAny<FulfilmentShipmentUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task S08_11_CancelableNotificationsRunOutsideWriteScope_InShipmentAndWarehouseServices()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var inventoryService = _fixture.GetService<IInventoryService>();
        var statusHandler = _fixture.GetService<IOrderStatusHandler>();
        var productService = _fixture.GetService<IProductService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Notify WH", "GB");
        var extraWarehouse = builder.CreateWarehouse("Delete WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var product = builder.CreateProduct("Notify Widget");
        builder.CreateProductWarehouse(product, warehouse, stock: 10, trackStock: true);
        var invoice = builder.CreateInvoice(total: 20m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        var lineItem = builder.CreateLineItem(order, product, quantity: 1, amount: 20m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // A scope opened inside the handler would silently NEST into any scope the service still held (same
        // DbContext and transaction) and succeed either way, so probe the ambient scope of the publishing flow.
        var scopeHeldDuringNotification = new Dictionary<Type, bool>();
        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<ICancelableNotification>(), It.IsAny<CancellationToken>()))
            .Returns((ICancelableNotification notification, CancellationToken _) =>
            {
                var heldBefore = scopeHeldDuringNotification.GetValueOrDefault(notification.GetType());
                scopeHeldDuringNotification[notification.GetType()] =
                    heldBefore || TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider);
                return Task.FromResult(false);
            });
        publisherMock
            .Setup(p => p.PublishAsync(It.IsAny<INotification>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var shipmentService = new ShipmentService(
            scopeProvider,
            inventoryService,
            statusHandler,
            productService,
            publisherMock.Object,
            new ShipmentFactory(),
            NullLogger<ShipmentService>.Instance);

        var created = await shipmentService.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order.Id,
            LineItems = new Dictionary<Guid, int> { [lineItem.Id] = 1 }
        });
        created.Success.ShouldBeTrue();

        var updated = await shipmentService.UpdateShipmentAsync(new UpdateShipmentParameters
        {
            ShipmentId = created.ResultObject!.Id,
            Carrier = "UPS",
            TrackingNumber = "1Z999"
        });
        updated.Success.ShouldBeTrue();

        var statusChanged = await shipmentService.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
        {
            ShipmentId = created.ResultObject.Id,
            NewStatus = ShipmentStatus.Shipped
        });
        statusChanged.Success.ShouldBeTrue();

        var warehouseService = new WarehouseService(
            scopeProvider,
            new WarehouseFactory(),
            new ShippingOptionFactory(),
            productService,
            publisherMock.Object,
            NullLogger<WarehouseService>.Instance);

        var whUpdated = await warehouseService.UpdateWarehouse(new UpdateWarehouseParameters
        {
            WarehouseId = warehouse.Id,
            Name = "Notify WH Updated"
        });
        whUpdated.Success.ShouldBeTrue();

        var whDeleted = await warehouseService.DeleteWarehouse(extraWarehouse.Id);
        whDeleted.Success.ShouldBeTrue();

        Type[] expectedNotificationTypes =
        [
            typeof(ShipmentCreatingNotification),
            typeof(ShipmentSavingNotification),
            typeof(ShipmentStatusChangingNotification),
            typeof(WarehouseSavingNotification),
            typeof(WarehouseDeletingNotification)
        ];
        foreach (var notificationType in expectedNotificationTypes)
        {
            scopeHeldDuringNotification.ShouldContainKey(notificationType);
            scopeHeldDuringNotification[notificationType].ShouldBeFalse(
                $"{notificationType.Name} was published while the service still held an EFCoreScope open.");
        }
    }

    /// <summary>
    /// One-shot: just before the cancel's SQL claim (<c>UPDATE merchelloShipments ... SET Status</c>) runs, applies a
    /// competing node's cancellation to the same row on the same connection and transaction.
    /// </summary>
    private sealed class CompetingShipmentCancelBeforeClaimInterceptor(Guid shipmentId) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Fired &&
                command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal) &&
                command.CommandText.Contains("merchelloShipments", StringComparison.Ordinal) &&
                (command.CommandText.Contains("\"Status\" =", StringComparison.Ordinal) ||
                 command.CommandText.Contains("[Status] =", StringComparison.Ordinal)))
            {
                Fired = true;
                await using var competing = command.Connection!.CreateCommand();
                competing.Transaction = command.Transaction;
                competing.CommandText =
                    "UPDATE \"merchelloShipments\" SET \"Status\" = @status, \"RowVersion\" = @rowVersion WHERE \"Id\" = @id";
                AddParameter(competing, "@status", (int)ShipmentStatus.Cancelled);
                AddParameter(competing, "@rowVersion", Guid.NewGuid().ToByteArray());
                AddParameter(competing, "@id", shipmentId.ToString().ToUpperInvariant());
                (await competing.ExecuteNonQueryAsync(cancellationToken)).ShouldBe(1);
            }

            return result;
        }

        private static void AddParameter(DbCommand command, string name, object value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }

    /// <summary>
    /// One-shot: when the service saves a new shipment for <paramref name="providerShipmentId"/>, adds a competing
    /// webhook's row for the same order and provider shipment id to the same SaveChanges batch.
    /// </summary>
    private sealed class CompetingProviderShipmentInsertInterceptor(string providerShipmentId) : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var mine = Fired || eventData.Context is null
                ? null
                : eventData.Context.ChangeTracker.Entries<Shipment>()
                    .Where(e => e.State == EntityState.Added && e.Entity.ProviderShipmentId == providerShipmentId)
                    .Select(e => e.Entity)
                    .FirstOrDefault();

            if (mine != null)
            {
                Fired = true;
                eventData.Context!.Add(new Shipment
                {
                    OrderId = mine.OrderId,
                    WarehouseId = mine.WarehouseId,
                    ProviderShipmentId = mine.ProviderShipmentId,
                    Address = mine.Address,
                    Status = mine.Status
                });
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
