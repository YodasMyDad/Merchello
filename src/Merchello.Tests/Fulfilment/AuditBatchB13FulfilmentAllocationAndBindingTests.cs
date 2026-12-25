using System.Security.Cryptography;
using System.Text;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Providers.ShipBob;
using Merchello.Core.Fulfilment.Providers.ShipBob.Models;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services;
using Merchello.Tests.Fulfilment.Providers.ShipBob;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment;

[Collection("Integration Tests")]
public class AuditBatchB13FulfilmentAllocationAndBindingTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB13FulfilmentAllocationAndBindingTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    // =========================================================================
    // S08-01: No 2x inventory allocation on webhooks, partial shipments, or poll->webhook
    // =========================================================================

    [Fact]
    public async Task S08_01_ShipBobOrderShippedWebhook_FullShipment_AllocatesOnceWithoutWipingSecondOrderReservation()
    {
        var fulfilmentService = _fixture.GetService<IFulfilmentService>();
        var configId = Guid.NewGuid();

        var config = new FulfilmentProviderConfiguration
        {
            Id = configId,
            ProviderKey = "shipbob",
            DisplayName = "ShipBob",
            IsEnabled = true,
            SettingsJson = """{"PersonalAccessToken":"pat_test","ChannelId":"1","WebhookSecret":"whsec_dGVzdF9zZWNyZXRfa2V5"}"""
        };
        await using (var db = _fixture.CreateDbContext())
        {
            db.ProviderConfigurations.Add(config);
            await db.SaveChangesAsync();
        }

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("3PL WH", "US");
        var shippingOption = builder.CreateShippingOption("3PL Ground", warehouse, fixedCost: 5m);
        var root = builder.CreateProductRoot("Widget A");
        var product = builder.CreateProduct("Widget A", root, price: 20m);
        product.Sku = "SKU-A";
        builder.AddWarehouseToProductRoot(root, warehouse);
        // Stock = 10, Reserved = 10 (5 for Order 1 + 5 for Order 2)
        builder.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: 10, trackStock: true);
        var invoice = builder.CreateInvoice("buyer@example.com", total: 105m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Processing);
        order.FulfilmentProviderConfigurationId = configId;
        order.FulfilmentProviderReference = "1001";
        var lineItem = builder.CreateLineItem(order, product, quantity: 5, amount: 20m);
        lineItem.Sku = "SKU-A";
        await builder.SaveChangesAsync();

        var api = new FakeShipBobApi();
        api.SetOrder(1001, order.Id, "Fulfilled", [("SKU-A", 5)],
            FakeShipBobApi.Parcel(9001, "Completed", [("SKU-A", 5)], trackingNumber: "1Z999AA10123456784"));
        var shipBobProvider = new ShipBobFulfilmentProvider(NullLogger<ShipBobFulfilmentProvider>.Instance, api);
        await shipBobProvider.ConfigureAsync(config);

        var payload = """
            {
              "topic": "order.shipped",
              "data": {
                "order_id": 1001,
                "status": "Completed",
                "shipment": {
                  "id": 9001,
                  "status": "Completed",
                  "tracking": {
                    "carrier": "UPS",
                    "tracking_number": "1Z999AA10123456784",
                    "tracking_url": "https://www.ups.com/track?tracknum=1Z999AA10123456784"
                  },
                  "products": [
                    { "sku": "SKU-A", "quantity": 5 }
                  ]
                }
              }
            }
            """;

        var controller = CreateWebhookController(shipBobProvider, config, fulfilmentService, payload, "msg-full-1", "whsec_dGVzdF9zZWNyZXRfa2V5");
        var actionResult = await controller.HandleWebhook("shipbob", CancellationToken.None);
        actionResult.ShouldBeOfType<OkObjectResult>();

        await using var verifyDb = _fixture.CreateDbContext();
        var pw = await verifyDb.ProductWarehouses.AsNoTracking()
            .SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        pw.Stock.ShouldBe(5);
        pw.ReservedStock.ShouldBe(5);

        var reloadedOrder = await verifyDb.Orders.AsNoTracking()
            .Include(o => o.Shipments)
            .SingleAsync(o => o.Id == order.Id);
        reloadedOrder.Status.ShouldBe(OrderStatus.Shipped);
        reloadedOrder.Shipments!.Count.ShouldBe(1);
        reloadedOrder.Shipments!.First().ExtendedData
            .ContainsKey(ShipmentService.UnallocatedLineItemIdsExtendedDataKey)
            .ShouldBeFalse();
    }

    [Fact]
    public async Task S08_01_ShipBobOrderShippedWebhook_PartialShipment_AllocatesOnlyShippedUnitsAndStaysPartiallyShipped()
    {
        var fulfilmentService = _fixture.GetService<IFulfilmentService>();
        var configId = Guid.NewGuid();

        var config = new FulfilmentProviderConfiguration
        {
            Id = configId,
            ProviderKey = "shipbob",
            DisplayName = "ShipBob",
            IsEnabled = true,
            SettingsJson = """{"PersonalAccessToken":"pat_test","ChannelId":"1","WebhookSecret":"whsec_dGVzdF9zZWNyZXRfa2V5"}"""
        };
        await using (var db = _fixture.CreateDbContext())
        {
            db.ProviderConfigurations.Add(config);
            await db.SaveChangesAsync();
        }

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("3PL Partial WH", "US");
        var shippingOption = builder.CreateShippingOption("3PL Ground", warehouse, fixedCost: 5m);
        var root = builder.CreateProductRoot("Widget P");
        var product = builder.CreateProduct("Widget P", root, price: 20m);
        product.Sku = "SKU-P";
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: 10, trackStock: true);
        var invoice = builder.CreateInvoice("partial@example.com", total: 105m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Processing);
        order.FulfilmentProviderConfigurationId = configId;
        order.FulfilmentProviderReference = "1002";
        var lineItem = builder.CreateLineItem(order, product, quantity: 5, amount: 20m);
        lineItem.Sku = "SKU-P";
        await builder.SaveChangesAsync();

        var api = new FakeShipBobApi();
        api.SetOrder(1002, order.Id, "PartiallyFulfilled", [("SKU-P", 5)],
            FakeShipBobApi.Parcel(9002, "Completed", [("SKU-P", 2)], trackingNumber: "794644790138"),
            FakeShipBobApi.Parcel(9003, "Processing", [("SKU-P", 3)]));
        var shipBobProvider = new ShipBobFulfilmentProvider(NullLogger<ShipBobFulfilmentProvider>.Instance, api);
        await shipBobProvider.ConfigureAsync(config);

        // Partial shipment: only 2 of 5 units shipped
        var payload = """
            {
              "topic": "order.shipped",
              "data": {
                "order_id": 1002,
                "status": "PartiallyFulfilled",
                "shipment": {
                  "id": 9002,
                  "status": "Completed",
                  "tracking": {
                    "carrier": "FedEx",
                    "tracking_number": "794644790138"
                  },
                  "products": [
                    { "sku": "SKU-P", "quantity": 2 }
                  ]
                }
              }
            }
            """;

        var controller = CreateWebhookController(shipBobProvider, config, fulfilmentService, payload, "msg-partial-1", "whsec_dGVzdF9zZWNyZXRfa2V5");
        var actionResult = await controller.HandleWebhook("shipbob", CancellationToken.None);
        actionResult.ShouldBeOfType<OkObjectResult>();

        await using var verifyDb = _fixture.CreateDbContext();
        var pw = await verifyDb.ProductWarehouses.AsNoTracking()
            .SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        pw.Stock.ShouldBe(8);
        pw.ReservedStock.ShouldBe(8);

        var reloadedOrder = await verifyDb.Orders.AsNoTracking()
            .Include(o => o.Shipments)
            .SingleAsync(o => o.Id == order.Id);
        reloadedOrder.Status.ShouldBe(OrderStatus.PartiallyShipped);
        reloadedOrder.Shipments!.Count.ShouldBe(1);
    }

    [Fact]
    public async Task S08_01_PollingStatusShippedFollowedByDelayedShipmentWebhook_AllocatesExactlyOnce()
    {
        var fulfilmentService = _fixture.GetService<IFulfilmentService>();
        var configId = Guid.NewGuid();
        await using (var db = _fixture.CreateDbContext())
        {
            db.ProviderConfigurations.Add(new FulfilmentProviderConfiguration
            {
                Id = configId,
                ProviderKey = "shipbob",
                DisplayName = "ShipBob",
                IsEnabled = true
            });
            await db.SaveChangesAsync();
        }

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("3PL Poll WH", "US");
        var shippingOption = builder.CreateShippingOption("3PL Ground", warehouse, fixedCost: 5m);
        var root = builder.CreateProductRoot("Widget Poll");
        var product = builder.CreateProduct("Widget Poll", root, price: 20m);
        product.Sku = "SKU-POLL";
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: 5, trackStock: true);
        var invoice = builder.CreateInvoice("poll@example.com", total: 105m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Processing);
        order.FulfilmentProviderConfigurationId = configId;
        order.FulfilmentProviderReference = "SB-ORDER-POLL";
        var lineItem = builder.CreateLineItem(order, product, quantity: 5, amount: 20m);
        lineItem.Sku = "SKU-POLL";
        await builder.SaveChangesAsync();

        // Step 1: Polling sees status=Shipped before shipment webhook arrives -> allocates 5 units and records status ledger
        var statusRes = await fulfilmentService.ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
        {
            ProviderReference = "SB-ORDER-POLL",
            ProviderStatus = "Completed",
            MappedStatus = OrderStatus.Shipped,
            ProviderConfigurationId = configId,
            ProviderKey = "shipbob"
        });
        statusRes.Success.ShouldBeTrue(string.Join("; ", statusRes.Messages.Select(m => m.Message)));

        // Step 2: Delayed shipment webhook arrives with tracking + 5 units -> creates Shipment row with ZERO second stock deduction
        var shipRes = await fulfilmentService.ProcessShipmentUpdateAsync(new FulfilmentShipmentUpdate
        {
            ProviderReference = "SB-ORDER-POLL",
            ProviderShipmentId = "SB-SHIP-9003",
            Carrier = "UPS",
            TrackingNumber = "1ZPOLL123",
            ShippedDate = DateTime.UtcNow,
            Items = [new FulfilmentShippedItem { Sku = "SKU-POLL", QuantityShipped = 5 }],
            ProviderConfigurationId = configId,
            ProviderKey = "shipbob"
        });
        shipRes.Success.ShouldBeTrue(string.Join("; ", shipRes.Messages.Select(m => m.Message)));

        await using var verifyDb = _fixture.CreateDbContext();
        var pw = await verifyDb.ProductWarehouses.AsNoTracking()
            .SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        pw.Stock.ShouldBe(5);
        pw.ReservedStock.ShouldBe(0);

        var shipments = await verifyDb.Shipments.AsNoTracking().Where(s => s.OrderId == order.Id).ToListAsync();
        shipments.Count.ShouldBe(1);
        shipments[0].TrackingNumber.ShouldBe("1ZPOLL123");
    }

    // =========================================================================
    // S08-04: Webhook order lookup enforces ProviderConfigurationId & excludes LocalPickup/manual
    // =========================================================================

    [Fact]
    public async Task S08_04_WebhookUpdates_RejectCrossProviderManualAndLocalPickupOrders()
    {
        var fulfilmentService = _fixture.GetService<IFulfilmentService>();
        var configAId = Guid.NewGuid();
        var configBId = Guid.NewGuid();
        await using (var db = _fixture.CreateDbContext())
        {
            db.ProviderConfigurations.Add(new FulfilmentProviderConfiguration
            {
                Id = configAId,
                ProviderKey = "shipbob",
                DisplayName = "ShipBob",
                IsEnabled = true
            });
            db.ProviderConfigurations.Add(new FulfilmentProviderConfiguration
            {
                Id = configBId,
                ProviderKey = "custom-3pl",
                DisplayName = "Custom 3PL",
                IsEnabled = true
            });
            await db.SaveChangesAsync();
        }

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Bind WH", "US");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var root = builder.CreateProductRoot("Protected Item");
        var product = builder.CreateProduct("Protected Item", root, price: 25m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 20, reservedStock: 6, trackStock: true);
        var invoice = builder.CreateInvoice("bind@example.com", total: 150m);

        // Order A owned by Provider A
        var orderA = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Processing);
        orderA.FulfilmentProviderConfigurationId = configAId;
        orderA.FulfilmentProviderReference = "REF-A";
        builder.CreateLineItem(orderA, product, quantity: 2, amount: 25m);

        // Order B: manual/unsubmitted order (no provider config / reference)
        var orderB = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Processing);
        orderB.FulfilmentProviderConfigurationId = null;
        orderB.FulfilmentProviderReference = null;
        builder.CreateLineItem(orderB, product, quantity: 2, amount: 25m);

        // Order C: LocalPickup order
        var orderC = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Processing);
        orderC.FulfillmentType = ShipmentType.LocalPickup;
        orderC.FulfilmentProviderConfigurationId = configBId;
        orderC.FulfilmentProviderReference = "REF-PICKUP";
        builder.CreateLineItem(orderC, product, quantity: 2, amount: 25m);
        await builder.SaveChangesAsync();

        // Provider B attempts to cancel Order A (owned by Provider A)
        var crossProviderStatus = await fulfilmentService.ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
        {
            ProviderReference = "REF-A",
            ProviderStatus = "Cancelled",
            MappedStatus = OrderStatus.Cancelled,
            ProviderConfigurationId = configBId,
            ProviderKey = "custom-3pl"
        });
        crossProviderStatus.Success.ShouldBeFalse();

        // Provider B attempts to ship Order A via shipment webhook
        var crossProviderShip = await fulfilmentService.ProcessShipmentUpdateAsync(new FulfilmentShipmentUpdate
        {
            ProviderReference = "REF-A",
            ProviderShipmentId = "EVIL-SHIP-1",
            TrackingNumber = "FAKE",
            ProviderConfigurationId = configBId,
            ProviderKey = "custom-3pl"
        });
        crossProviderShip.Success.ShouldBeFalse();

        // Provider B attempts GUID fallback against unsubmitted manual Order B
        var manualOrderHijack = await fulfilmentService.ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
        {
            ProviderReference = orderB.Id.ToString(),
            ProviderStatus = "Cancelled",
            MappedStatus = OrderStatus.Cancelled,
            ProviderConfigurationId = configBId,
            ProviderKey = "custom-3pl"
        });
        manualOrderHijack.Success.ShouldBeFalse();

        // Provider B attempts to mutate LocalPickup Order C
        var pickupHijack = await fulfilmentService.ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
        {
            ProviderReference = "REF-PICKUP",
            ProviderStatus = "Shipped",
            MappedStatus = OrderStatus.Shipped,
            ProviderConfigurationId = configBId,
            ProviderKey = "custom-3pl"
        });
        pickupHijack.Success.ShouldBeFalse();

        // Verify all 3 orders and warehouse stock remained untouched
        await using var verifyDb = _fixture.CreateDbContext();
        (await verifyDb.Orders.AsNoTracking().SingleAsync(o => o.Id == orderA.Id)).Status.ShouldBe(OrderStatus.Processing);
        (await verifyDb.Orders.AsNoTracking().SingleAsync(o => o.Id == orderB.Id)).Status.ShouldBe(OrderStatus.Processing);
        (await verifyDb.Orders.AsNoTracking().SingleAsync(o => o.Id == orderC.Id)).Status.ShouldBe(OrderStatus.Processing);
        var pw = await verifyDb.ProductWarehouses.AsNoTracking().SingleAsync(x => x.ProductId == product.Id);
        pw.Stock.ShouldBe(20);
        pw.ReservedStock.ShouldBe(6);
    }

    // =========================================================================
    // S08-07: ShipBob multi-shipment polling aggregates across all active shipments
    // =========================================================================

    [Fact]
    public void S08_07_ShipBobMapStatusUpdate_AggregatesMultipleShipmentsInsteadOfUsingLatestAlone()
    {
        FulfilmentStatusUpdate Invoke(ShipBobOrderResponse order) => ShipBobOrderMapper.MapStatus(order, "SB-MULTI-1");

        var t1 = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        // Shipment 1 Delivered (newer), Shipment 2 Processing (older) -> PartiallyShipped (NOT Completed!)
        var deliveredAndProcessing = Invoke(new ShipBobOrderResponse
        {
            Status = "PartiallyFulfilled",
            Shipments =
            [
                new ShipBobShipment { Id = 1, Status = "Delivered", LastUpdatedAt = t2 },
                new ShipBobShipment { Id = 2, Status = "Processing", LastUpdatedAt = t1 }
            ]
        });
        deliveredAndProcessing.MappedStatus.ShouldBe(OrderStatus.PartiallyShipped);

        // Shipment 1 Delivered (newer), Shipment 2 Exception (older) -> PartiallyShipped, as in ShipBob's own order status
        // table (https://developer.shipbob.com/2026-01/status-reference), and never Completed
        var deliveredAndException = Invoke(new ShipBobOrderResponse
        {
            Status = "PartiallyFulfilled",
            Shipments =
            [
                new ShipBobShipment { Id = 1, Status = "Delivered", LastUpdatedAt = t2 },
                new ShipBobShipment { Id = 2, Status = "Exception", LastUpdatedAt = t1 }
            ]
        });
        deliveredAndException.MappedStatus.ShouldBe(OrderStatus.PartiallyShipped);

        // All active shipments Delivered (ignoring a cancelled shipment) -> Completed
        var allDelivered = Invoke(new ShipBobOrderResponse
        {
            Status = "Completed",
            Shipments =
            [
                new ShipBobShipment { Id = 1, Status = "Delivered", LastUpdatedAt = t2 },
                new ShipBobShipment { Id = 2, Status = "Delivered", LastUpdatedAt = t1 },
                new ShipBobShipment { Id = 3, Status = "Cancelled", LastUpdatedAt = t1 }
            ]
        });
        allDelivered.MappedStatus.ShouldBe(OrderStatus.Completed);

        // One Delivered + one Shipped (Completed/InTransit) -> Shipped (not all Completed yet)
        var deliveredAndShipped = Invoke(new ShipBobOrderResponse
        {
            Status = "Completed",
            Shipments =
            [
                new ShipBobShipment { Id = 1, Status = "Delivered", LastUpdatedAt = t2 },
                new ShipBobShipment { Id = 2, Status = "Completed", LastUpdatedAt = t1 }
            ]
        });
        deliveredAndShipped.MappedStatus.ShouldBe(OrderStatus.Shipped);
    }

    private static FulfilmentWebhookController CreateWebhookController(
        ShipBobFulfilmentProvider provider,
        FulfilmentProviderConfiguration config,
        IFulfilmentService fulfilmentService,
        string payload,
        string webhookId,
        string webhookSecret)
    {
        var providerManagerMock = new Mock<IFulfilmentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("shipbob", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(provider, config));

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var secretBytes = Encoding.UTF8.GetBytes(webhookSecret);
        var signedContent = $"{webhookId}.{timestamp}.{payload}";
        var sig = Convert.ToBase64String(HMACSHA256.HashData(secretBytes, Encoding.UTF8.GetBytes(signedContent)));

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        httpContext.Request.ContentType = "application/json";
        httpContext.Request.Headers["webhook-id"] = webhookId;
        httpContext.Request.Headers["webhook-timestamp"] = timestamp;
        httpContext.Request.Headers["webhook-signature"] = $"v1,{sig}";

        var controller = new FulfilmentWebhookController(
            providerManagerMock.Object,
            fulfilmentService,
            NullLogger<FulfilmentWebhookController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
        return controller;
    }
}
