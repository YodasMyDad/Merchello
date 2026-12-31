using System.Text;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

[Collection("Integration Tests")]
public class OrderDataSyncStatusResyncTests : IClassFixture<ServiceTestFixture>
{
    private const string OrdersHeader =
        "Name,Email,Created at,Financial Status,Paid at,Fulfillment Status,Fulfilled at,Cancelled at,Currency,Subtotal,Shipping,Taxes,Total,Discount Code,Discount Amount,Refunded Amount,Outstanding Balance,Payment Method,Shipping Method,Tracking Number,Tracking Company,Tracking URL,Lineitem quantity,Lineitem name,Lineitem price,Lineitem sku,Lineitem taxable,Billing Name,Billing Address1,Billing City,Billing Country,Billing Zip\n";

    private readonly ServiceTestFixture _fixture;

    public OrderDataSyncStatusResyncTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task Reimport_UnfulfilledToFulfilled_AdvancesStatusCreatesShipment_AndSecondRunIsNoOp()
    {
        await SeedWarehouseAsync();
        var dataSyncService = _fixture.GetService<IDataSyncService>();

        // Run 1: Paid + unfulfilled
        var run1Csv = OrdersHeader + BuildOrderRow(
            orderNumber: "RS-1001",
            financialStatus: "paid",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "unfulfilled");

        var run1 = await ImportOrdersAsync(dataSyncService, "orders-r1.csv", run1Csv);
        run1.Status.ShouldBe(DataSyncRunStatus.Completed);
        run1.ItemsCreated.ShouldBe(1);
        run1.ItemsUpdated.ShouldBe(0);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await LoadInvoiceAsync(db, "RS-1001");
            inv.Orders!.Single().Status.ShouldBe(OrderStatus.ReadyToFulfill);
            inv.Orders!.Single().Shipments!.Count.ShouldBe(0);
        }

        // Run 2: Same order now fulfilled with tracking details
        var run2Csv = OrdersHeader + BuildOrderRow(
            orderNumber: "RS-1001",
            financialStatus: "paid",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "fulfilled",
            fulfilledAt: "2026-01-12T15:30:00Z",
            trackingNumber: "RM123456789GB",
            trackingCompany: "Royal Mail",
            trackingUrl: "https://track.example.com/RM123456789GB");

        var run2 = await ImportOrdersAsync(dataSyncService, "orders-r2.csv", run2Csv);
        run2.Status.ShouldBe(DataSyncRunStatus.Completed);
        run2.ItemsCreated.ShouldBe(0);
        run2.ItemsUpdated.ShouldBe(1);
        run2.ItemsSkipped.ShouldBe(0);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await LoadInvoiceAsync(db, "RS-1001");
            var order = inv.Orders!.Single();
            order.Status.ShouldBe(OrderStatus.Completed);
            order.ShippedDate.ShouldNotBeNull();
            order.CompletedDate.ShouldNotBeNull();
            order.Shipments!.Count.ShouldBe(1);

            var shipment = order.Shipments!.Single();
            shipment.Status.ShouldBe(ShipmentStatus.Delivered);
            shipment.TrackingNumber.ShouldBe("RM123456789GB");
            shipment.Carrier.ShouldBe("Royal Mail");
            shipment.TrackingUrl.ShouldBe("https://track.example.com/RM123456789GB");
            shipment.ActualDeliveryDate.ShouldNotBeNull();
            inv.Payments!.Count.ShouldBe(1);
        }

        // Run 3: Identical export again must be a clean no-op
        var run3 = await ImportOrdersAsync(dataSyncService, "orders-r3.csv", run2Csv);
        run3.Status.ShouldBe(DataSyncRunStatus.Completed);
        run3.ItemsCreated.ShouldBe(0);
        run3.ItemsUpdated.ShouldBe(0);
        run3.ItemsSkipped.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await LoadInvoiceAsync(db, "RS-1001");
            inv.Orders!.Single().Shipments!.Count.ShouldBe(1);
            inv.Payments!.Count.ShouldBe(1);
        }
    }

    [Fact]
    public async Task Reimport_PartialThenCompleted_UpgradesShipmentAndBackfillsTrackingWithoutDuplicatingShipment()
    {
        await SeedWarehouseAsync();
        var dataSyncService = _fixture.GetService<IDataSyncService>();

        // Run 1: Unfulfilled
        var run1 = await ImportOrdersAsync(dataSyncService, "step1.csv", OrdersHeader + BuildOrderRow(
            orderNumber: "RS-2001",
            financialStatus: "paid",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "unfulfilled"));
        run1.ItemsCreated.ShouldBe(1);

        // Run 2: Partially shipped without tracking
        var run2 = await ImportOrdersAsync(dataSyncService, "step2.csv", OrdersHeader + BuildOrderRow(
            orderNumber: "RS-2001",
            financialStatus: "paid",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "partial",
            fulfilledAt: "2026-01-11T09:00:00Z"));
        run2.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await LoadInvoiceAsync(db, "RS-2001");
            var order = inv.Orders!.Single();
            order.Status.ShouldBe(OrderStatus.PartiallyShipped);
            order.Shipments!.Count.ShouldBe(1);
            order.Shipments!.Single().Status.ShouldBe(ShipmentStatus.Shipped);
            order.Shipments!.Single().TrackingNumber.ShouldBeNull();
        }

        // Run 3: Fulfilled + tracking backfilled
        var run3 = await ImportOrdersAsync(dataSyncService, "step3.csv", OrdersHeader + BuildOrderRow(
            orderNumber: "RS-2001",
            financialStatus: "paid",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "fulfilled",
            fulfilledAt: "2026-01-12T16:00:00Z",
            trackingNumber: "DPD998877",
            trackingCompany: "DPD",
            trackingUrl: "https://dpd.example.com/DPD998877"));
        run3.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await LoadInvoiceAsync(db, "RS-2001");
            var order = inv.Orders!.Single();
            order.Status.ShouldBe(OrderStatus.Completed);
            order.Shipments!.Count.ShouldBe(1);

            var shipment = order.Shipments!.Single();
            shipment.Status.ShouldBe(ShipmentStatus.Delivered);
            shipment.TrackingNumber.ShouldBe("DPD998877");
            shipment.Carrier.ShouldBe("DPD");
            shipment.TrackingUrl.ShouldBe("https://dpd.example.com/DPD998877");
            shipment.ActualDeliveryDate.ShouldNotBeNull();
        }
    }

    [Fact]
    public async Task Reimport_CustomOrderStatus_PreservedWhenCoreStatusUnchanged_ClearedWhenCoreStatusAdvances()
    {
        await SeedWarehouseAsync();
        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var customStatusService = _fixture.GetService<ICustomOrderStatusService>();

        var customStatusRes = await customStatusService.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "awaiting-embroidery",
            Name = "Awaiting Embroidery",
            ColorHex = "#3b82f6",
            MappedOrderStatus = OrderStatus.ReadyToFulfill,
            SortOrder = 10,
            IsActive = true
        });
        customStatusRes.Success.ShouldBeTrue();
        var customStatusId = customStatusRes.ResultObject!.Id;

        var csvPartial = OrdersHeader + BuildOrderRow(
            orderNumber: "RS-3001",
            financialStatus: "paid",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "partial",
            fulfilledAt: "2026-01-11T10:00:00Z");

        var run1 = await ImportOrdersAsync(dataSyncService, "cs1.csv", csvPartial);
        run1.ItemsCreated.ShouldBe(1);

        Guid orderId;
        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await LoadInvoiceAsync(db, "RS-3001");
            orderId = inv.Orders!.Single().Id;
        }

        // Assign custom status without overwriting PartiallyShipped core status
        var assignRes = await customStatusService.AssignToOrderAsync(new AssignCustomOrderStatusParameters
        {
            OrderId = orderId,
            CustomOrderStatusId = customStatusId,
            Reason = "Embroidery queue",
            SyncMappedOrderStatus = false
        });
        assignRes.Success.ShouldBeTrue();

        // Run 2: Same core status (partial) but backfills tracking -> CustomOrderStatusId MUST be preserved!
        var csvPartialWithTracking = OrdersHeader + BuildOrderRow(
            orderNumber: "RS-3001",
            financialStatus: "paid",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "partial",
            fulfilledAt: "2026-01-11T10:00:00Z",
            trackingNumber: "TRK-CUSTOM-1",
            trackingCompany: "DHL");

        var run2 = await ImportOrdersAsync(dataSyncService, "cs2.csv", csvPartialWithTracking);
        run2.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await LoadInvoiceAsync(db, "RS-3001");
            var order = inv.Orders!.Single();
            order.Status.ShouldBe(OrderStatus.PartiallyShipped);
            order.CustomOrderStatusId.ShouldBe(customStatusId);
            order.Shipments!.Single().TrackingNumber.ShouldBe("TRK-CUSTOM-1");
        }

        // Run 3: Core status advances PartiallyShipped -> Completed -> CustomOrderStatusId MUST clear!
        var csvCompleted = OrdersHeader + BuildOrderRow(
            orderNumber: "RS-3001",
            financialStatus: "paid",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "fulfilled",
            fulfilledAt: "2026-01-13T12:00:00Z",
            trackingNumber: "TRK-CUSTOM-1",
            trackingCompany: "DHL");

        var run3 = await ImportOrdersAsync(dataSyncService, "cs3.csv", csvCompleted);
        run3.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await LoadInvoiceAsync(db, "RS-3001");
            var order = inv.Orders!.Single();
            order.Status.ShouldBe(OrderStatus.Completed);
            order.CustomOrderStatusId.ShouldBeNull();
        }
    }

    [Fact]
    public async Task Reimport_ForwardOnlyGuard_DoesNotRegressCompletedOrProcessingOrderFromOlderExport()
    {
        await SeedWarehouseAsync();
        var dataSyncService = _fixture.GetService<IDataSyncService>();

        // Run 1: Import 1 fulfilled order and 1 unfulfilled order
        var run1 = await ImportOrdersAsync(
            dataSyncService,
            "fwd1.csv",
            OrdersHeader +
            BuildOrderRow("RS-4001", financialStatus: "paid", paidAt: "2026-01-10T10:00:05Z", fulfillmentStatus: "fulfilled", fulfilledAt: "2026-01-11T10:00:00Z", trackingNumber: "TRK-4001") +
            BuildOrderRow("RS-4002", financialStatus: "paid", paidAt: "2026-01-10T10:00:05Z", fulfillmentStatus: "unfulfilled"));
        run1.ItemsCreated.ShouldBe(2);

        // Manually progress RS-4002 to Processing inside Merchello
        await using (var db = _fixture.CreateDbContext())
        {
            var inv2 = await LoadInvoiceAsync(db, "RS-4002");
            inv2.Orders!.Single().Status = OrderStatus.Processing;
            await db.SaveChangesAsync();
        }

        // Run 2: Older CSV claiming both are unfulfilled without tracking
        var run2 = await ImportOrdersAsync(
            dataSyncService,
            "fwd2-stale.csv",
            OrdersHeader +
            BuildOrderRow("RS-4001", financialStatus: "paid", paidAt: "2026-01-10T10:00:05Z", fulfillmentStatus: "unfulfilled") +
            BuildOrderRow("RS-4002", financialStatus: "paid", paidAt: "2026-01-10T10:00:05Z", fulfillmentStatus: "unfulfilled"));

        run2.ItemsUpdated.ShouldBe(0);
        run2.ItemsSkipped.ShouldBe(2);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv1 = await LoadInvoiceAsync(db, "RS-4001");
            inv1.Orders!.Single().Status.ShouldBe(OrderStatus.Completed);
            inv1.Orders!.Single().Shipments!.Single().Status.ShouldBe(ShipmentStatus.Delivered);
            inv1.Orders!.Single().Shipments!.Single().TrackingNumber.ShouldBe("TRK-4001");

            var inv2 = await LoadInvoiceAsync(db, "RS-4002");
            inv2.Orders!.Single().Status.ShouldBe(OrderStatus.Processing);
        }
    }

    [Fact]
    public async Task Reimport_PaymentAndRefundProgression_ReconcilesDeltasWithLockedExchangeRate()
    {
        await SeedWarehouseAsync();
        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var paymentService = _fixture.GetService<IPaymentService>();

        // Run 1: Pending payment, unfulfilled
        var run1 = await ImportOrdersAsync(dataSyncService, "pay1.csv", OrdersHeader + BuildOrderRow(
            orderNumber: "RS-5001",
            financialStatus: "pending",
            fulfillmentStatus: "unfulfilled",
            total: "100.00",
            subtotal: "100.00",
            shipping: "0.00",
            outstandingBalance: "100.00"));
        run1.ItemsCreated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await LoadInvoiceAsync(db, "RS-5001");
            inv.Orders!.Single().Status.ShouldBe(OrderStatus.Pending);
            inv.Payments!.Count.ShouldBe(0);
        }

        // Run 2: Paid
        var run2 = await ImportOrdersAsync(dataSyncService, "pay2.csv", OrdersHeader + BuildOrderRow(
            orderNumber: "RS-5001",
            financialStatus: "paid",
            paidAt: "2026-01-10T12:00:00Z",
            fulfillmentStatus: "unfulfilled",
            total: "100.00",
            subtotal: "100.00",
            shipping: "0.00",
            outstandingBalance: "0.00"));
        run2.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await LoadInvoiceAsync(db, "RS-5001");
            inv.Orders!.Single().Status.ShouldBe(OrderStatus.ReadyToFulfill);
            paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = inv.Payments!,
                InvoiceTotal = inv.Total,
                CurrencyCode = inv.CurrencyCode
            }).Status.ShouldBe(InvoicePaymentStatus.Paid);
        }

        // Run 3: Partially refunded (30.00)
        var run3 = await ImportOrdersAsync(dataSyncService, "pay3.csv", OrdersHeader + BuildOrderRow(
            orderNumber: "RS-5001",
            financialStatus: "partially_refunded",
            paidAt: "2026-01-10T12:00:00Z",
            fulfillmentStatus: "unfulfilled",
            total: "100.00",
            subtotal: "100.00",
            shipping: "0.00",
            refundedAmount: "30.00",
            outstandingBalance: "0.00"));
        run3.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await LoadInvoiceAsync(db, "RS-5001");
            var details = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = inv.Payments!,
                InvoiceTotal = inv.Total,
                CurrencyCode = inv.CurrencyCode
            });
            details.Status.ShouldBe(InvoicePaymentStatus.PartiallyRefunded);
            details.TotalRefunded.ShouldBe(30.00m);
        }

        // Run 4: Fully refunded (remaining 70.00 delta)
        var run4 = await ImportOrdersAsync(dataSyncService, "pay4.csv", OrdersHeader + BuildOrderRow(
            orderNumber: "RS-5001",
            financialStatus: "refunded",
            paidAt: "2026-01-10T12:00:00Z",
            fulfillmentStatus: "unfulfilled",
            total: "100.00",
            subtotal: "100.00",
            shipping: "0.00",
            refundedAmount: "100.00",
            outstandingBalance: "0.00"));
        run4.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await LoadInvoiceAsync(db, "RS-5001");
            var details = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = inv.Payments!,
                InvoiceTotal = inv.Total,
                CurrencyCode = inv.CurrencyCode
            });
            details.Status.ShouldBe(InvoicePaymentStatus.Refunded);
            details.TotalRefunded.ShouldBe(100.00m);

            // Distinct transaction IDs on each refund delta
            var txIds = inv.Payments!.Select(p => p.TransactionId).ToList();
            txIds.Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(txIds.Count);
        }
    }

    [Fact]
    public async Task Reimport_Cancellation_CancelsInvoiceAndOrderAndClearsCustomStatus()
    {
        await SeedWarehouseAsync();
        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var customStatusService = _fixture.GetService<ICustomOrderStatusService>();

        var customStatusRes = await customStatusService.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "packing",
            Name = "Packing",
            ColorHex = "#f59e0b",
            MappedOrderStatus = OrderStatus.ReadyToFulfill,
            SortOrder = 5,
            IsActive = true
        });
        customStatusRes.Success.ShouldBeTrue();

        var run1 = await ImportOrdersAsync(dataSyncService, "cancel1.csv", OrdersHeader + BuildOrderRow(
            orderNumber: "RS-6001",
            financialStatus: "paid",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "unfulfilled"));
        run1.ItemsCreated.ShouldBe(1);

        Guid orderId;
        await using (var db = _fixture.CreateDbContext())
        {
            orderId = (await LoadInvoiceAsync(db, "RS-6001")).Orders!.Single().Id;
        }

        await customStatusService.AssignToOrderAsync(new AssignCustomOrderStatusParameters
        {
            OrderId = orderId,
            CustomOrderStatusId = customStatusRes.ResultObject!.Id,
            SyncMappedOrderStatus = false
        });

        // Run 2: Cancelled + refunded
        var run2 = await ImportOrdersAsync(dataSyncService, "cancel2.csv", OrdersHeader + BuildOrderRow(
            orderNumber: "RS-6001",
            financialStatus: "refunded",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "unfulfilled",
            cancelledAt: "2026-01-11T14:00:00Z",
            refundedAmount: "60.00"));
        run2.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv = await LoadInvoiceAsync(db, "RS-6001");
            inv.IsCancelled.ShouldBeTrue();
            inv.DateCancelled.ShouldNotBeNull();
            var order = inv.Orders!.Single();
            order.Status.ShouldBe(OrderStatus.Cancelled);
            order.CustomOrderStatusId.ShouldBeNull();
        }
    }

    [Fact]
    public async Task Reimport_UpdateModes_CreateOnlySkips_PatchNonEmptyFillsBlankOnly_CreateAndUpdateUpdatesTracking()
    {
        await SeedWarehouseAsync();
        var dataSyncService = _fixture.GetService<IDataSyncService>();

        // Run 1: Fulfilled with initial tracking number but blank tracking URL
        var run1 = await ImportOrdersAsync(dataSyncService, "mode1.csv", OrdersHeader + BuildOrderRow(
            orderNumber: "RS-7001",
            financialStatus: "paid",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "fulfilled",
            fulfilledAt: "2026-01-11T10:00:00Z",
            trackingNumber: "OLD-TRACK",
            trackingCompany: "Royal Mail",
            trackingUrl: ""));
        run1.ItemsCreated.ShouldBe(1);

        var updatedCsv = OrdersHeader + BuildOrderRow(
            orderNumber: "RS-7001",
            financialStatus: "paid",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "fulfilled",
            fulfilledAt: "2026-01-11T10:00:00Z",
            trackingNumber: "NEW-TRACK",
            trackingCompany: "DHL",
            trackingUrl: "https://track.example.com/NEW-TRACK");

        // CreateOnly skips existing completely
        var createOnlyRun = await ImportOrdersAsync(dataSyncService, "mode2-createonly.csv", updatedCsv, opts =>
        {
            opts.UpdateMode = DataSyncUpdateMode.CreateOnly;
        });
        createOnlyRun.ItemsUpdated.ShouldBe(0);
        createOnlyRun.ItemsSkipped.ShouldBe(1);

        // PatchNonEmpty fills blank TrackingUrl ONLY, keeping OLD-TRACK & Royal Mail
        var patchRun = await ImportOrdersAsync(dataSyncService, "mode3-patch.csv", updatedCsv, opts =>
        {
            opts.UpdateMode = DataSyncUpdateMode.PatchNonEmpty;
        });
        patchRun.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var shipment = (await LoadInvoiceAsync(db, "RS-7001")).Orders!.Single().Shipments!.Single();
            shipment.TrackingNumber.ShouldBe("OLD-TRACK");
            shipment.Carrier.ShouldBe("Royal Mail");
            shipment.TrackingUrl.ShouldBe("https://track.example.com/NEW-TRACK");
        }

        // CreateAndUpdate replaces changed non-empty TrackingNumber & Carrier
        var updateRun = await ImportOrdersAsync(dataSyncService, "mode4-update.csv", updatedCsv, opts =>
        {
            opts.UpdateMode = DataSyncUpdateMode.CreateAndUpdate;
        });
        updateRun.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var shipment = (await LoadInvoiceAsync(db, "RS-7001")).Orders!.Single().Shipments!.Single();
            shipment.TrackingNumber.ShouldBe("NEW-TRACK");
            shipment.Carrier.ShouldBe("DHL");
            shipment.TrackingUrl.ShouldBe("https://track.example.com/NEW-TRACK");
        }
    }

    [Fact]
    public async Task Reimport_NativeNonImportedOrder_IsNeverModifiedAndLogsInfoIssue()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse");
        var customer = dataBuilder.CreateCustomer("native@example.com", "Nora", "Native");
        var invoice = dataBuilder.CreateInvoice("native@example.com", total: 60m, customer: customer);
        invoice.InvoiceNumber = "WEB-9001";
        invoice.Source = new InvoiceSource { Type = Constants.InvoiceSources.Web, DisplayName = "Web Checkout" };
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var csv = OrdersHeader + BuildOrderRow(
            orderNumber: "WEB-9001",
            email: "native@example.com",
            financialStatus: "paid",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "fulfilled",
            fulfilledAt: "2026-01-12T10:00:00Z",
            trackingNumber: "SHOULD-NOT-APPLY");

        var run = await ImportOrdersAsync(dataSyncService, "native-collision.csv", csv);
        run.ItemsCreated.ShouldBe(0);
        run.ItemsUpdated.ShouldBe(0);
        run.ItemsSkipped.ShouldBe(1);

        var issues = await dataSyncService.GetRunIssuesAsync(new DataSyncIssueQueryParameters { RunId = run.Id });
        issues.Items.ShouldContain(i => i.Code == "native_order_skipped" && i.Severity == DataSyncIssueSeverity.Info);

        await using (var db = _fixture.CreateDbContext())
        {
            var reloaded = await LoadInvoiceAsync(db, "WEB-9001");
            reloaded.Orders!.Single().Status.ShouldBe(OrderStatus.ReadyToFulfill);
            reloaded.Orders!.Single().Shipments!.Count.ShouldBe(0);
        }
    }

    [Fact]
    public async Task DryRunPreview_AccuratelyDistinguishesCreateUpdateSkip_IncludingPrefixOverride()
    {
        await SeedWarehouseAsync();
        var dataSyncService = _fixture.GetService<IDataSyncService>();

        // Seed 2 imported orders with prefix SHP-
        var run1Csv = OrdersHeader +
            BuildOrderRow("1001", financialStatus: "paid", paidAt: "2026-01-10T10:00:05Z", fulfillmentStatus: "unfulfilled") +
            BuildOrderRow("1002", financialStatus: "paid", paidAt: "2026-01-10T10:00:05Z", fulfillmentStatus: "fulfilled", fulfilledAt: "2026-01-11T10:00:00Z", trackingNumber: "TRK-1002");

        var run1 = await ImportOrdersAsync(dataSyncService, "preview-r1.csv", run1Csv, opts =>
        {
            opts.InvoiceNumberPrefixOverride = "SHP-";
        });
        run1.ItemsCreated.ShouldBe(2);

        // Next export: 1001 now fulfilled (WillUpdate), 1002 unchanged (WillSkip), 1003 new (WillCreate)
        var run2Csv = OrdersHeader +
            BuildOrderRow("1001", financialStatus: "paid", paidAt: "2026-01-10T10:00:05Z", fulfillmentStatus: "fulfilled", fulfilledAt: "2026-01-12T10:00:00Z", trackingNumber: "TRK-1001") +
            BuildOrderRow("1002", financialStatus: "paid", paidAt: "2026-01-10T10:00:05Z", fulfillmentStatus: "fulfilled", fulfilledAt: "2026-01-11T10:00:00Z", trackingNumber: "TRK-1002") +
            BuildOrderRow("1003", financialStatus: "paid", paidAt: "2026-01-12T10:00:05Z", fulfillmentStatus: "unfulfilled");

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(run2Csv));
        var sessionRes = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream,
            FileName = "preview-r2.csv"
        });
        sessionRes.Success.ShouldBeTrue();

        var opts = sessionRes.ResultObject!.Options;
        opts.InvoiceNumberPrefixOverride = "SHP-";
        opts.UpdateMode = DataSyncUpdateMode.CreateAndUpdate;

        var updated = await dataSyncService.UpdateSessionAsync(sessionRes.ResultObject.Id, new UpdateDataSyncSessionDto
        {
            Options = opts
        });
        updated.Success.ShouldBeTrue();

        var preview = updated.ResultObject!.DryRunPreview!;
        preview.WillCreateCount.ShouldBe(1);
        preview.WillUpdateCount.ShouldBe(1);
        preview.WillSkipCount.ShouldBe(1);
        preview.HistoricalSafetyGuarantees.ShouldContain(g => g.Contains("Re-importing orders syncs forward lifecycle updates", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RevertingDeltaSyncRun_PreservesOriginalInvoiceAndReportsSkippedUpdate()
    {
        await SeedWarehouseAsync();
        var dataSyncService = _fixture.GetService<IDataSyncService>();

        var run1 = await ImportOrdersAsync(dataSyncService, "rev1.csv", OrdersHeader + BuildOrderRow(
            orderNumber: "RS-8001",
            financialStatus: "paid",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "unfulfilled"));
        run1.ItemsCreated.ShouldBe(1);

        var run2 = await ImportOrdersAsync(dataSyncService, "rev2.csv", OrdersHeader + BuildOrderRow(
            orderNumber: "RS-8001",
            financialStatus: "paid",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: "fulfilled",
            fulfilledAt: "2026-01-12T10:00:00Z",
            trackingNumber: "TRK-8001"));
        run2.ItemsUpdated.ShouldBe(1);

        var revertRun2 = await dataSyncService.RevertRunAsync(run2.Id);
        revertRun2.Success.ShouldBeTrue();
        revertRun2.ResultObject!.StageMessage.ShouldNotBeNull();
        revertRun2.ResultObject.StageMessage.ShouldContain("could not be reverted");
        revertRun2.ResultObject.StageMessage.ShouldContain("updated invoice");

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Invoices.AsNoTracking().AnyAsync(i => i.InvoiceNumber == "RS-8001")).ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reimport_OrderOnHold_ShippedOrCancelledInTheSourceStore_ClearsTheHoldRecord(bool isCancelled)
    {
        await SeedWarehouseAsync();
        var dataSyncService = _fixture.GetService<IDataSyncService>();
        await ImportOrdersAsync(dataSyncService, "held-1.csv", OrdersHeader + BuildOrderRow(
            orderNumber: "RS-HELD", paidAt: "2026-01-10T10:00:05Z"));
        var orderId = await _fixture.DbContext.Orders.Select(o => o.Id).SingleAsync();
        (await _fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = orderId,
            NewStatus = OrderStatus.OnHold
        })).ResultObject.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync()).ProtectedExtendedDataJson.ShouldNotBeNull();

        await ImportOrdersAsync(dataSyncService, "held-2.csv", OrdersHeader + BuildOrderRow(
            orderNumber: "RS-HELD",
            paidAt: "2026-01-10T10:00:05Z",
            fulfillmentStatus: isCancelled ? "unfulfilled" : "fulfilled",
            fulfilledAt: isCancelled ? "" : "2026-01-12T15:30:00Z",
            cancelledAt: isCancelled ? "2026-01-12T15:30:00Z" : ""));

        var order = await _fixture.DbContext.Orders.AsNoTracking().SingleAsync();
        order.Status.ShouldBe(isCancelled ? OrderStatus.Cancelled : OrderStatus.Completed);
        order.ProtectedExtendedDataJson.ShouldBeNull();
    }

    private async Task SeedWarehouseAsync()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        dataBuilder.CreateWarehouse("Main Warehouse");
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private static async Task<DataSyncRunDto> ImportOrdersAsync(
        IDataSyncService dataSyncService,
        string fileName,
        string csv,
        Action<DataSyncImportOptionsDto>? configureOptions = null)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var sessionRes = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream,
            FileName = fileName
        });
        sessionRes.Success.ShouldBeTrue();
        var session = sessionRes.ResultObject!;
        session.EntityType.ShouldBe(DataSyncEntityType.Orders);

        if (configureOptions != null)
        {
            configureOptions(session.Options);
            var updated = await dataSyncService.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto
            {
                Options = session.Options
            });
            updated.Success.ShouldBeTrue();
        }

        var commitRes = await dataSyncService.CommitSessionAsync(session.Id, null, "TestRunner");
        commitRes.Success.ShouldBeTrue();
        var processed = await dataSyncService.TryProcessNextQueuedRunAsync();
        processed.ShouldBeTrue();
        var finalRun = await dataSyncService.GetRunAsync(commitRes.ResultObject!.Id);
        finalRun.ShouldNotBeNull();
        return finalRun!;
    }

    private static Task<Invoice> LoadInvoiceAsync(Core.Data.MerchelloDbContext db, string invoiceNumber) =>
        db.Invoices
            .AsSplitQuery()
            .Include(i => i.Orders!).ThenInclude(o => o.LineItems)
            .Include(i => i.Orders!).ThenInclude(o => o.Shipments)
            .Include(i => i.Payments)
            .SingleAsync(i => i.InvoiceNumber == invoiceNumber);

    private static string BuildOrderRow(
        string orderNumber,
        string email = "buyer@example.com",
        string createdAt = "2026-01-10T10:00:00Z",
        string financialStatus = "paid",
        string paidAt = "",
        string fulfillmentStatus = "unfulfilled",
        string fulfilledAt = "",
        string cancelledAt = "",
        string currency = "USD",
        string subtotal = "50.00",
        string shipping = "10.00",
        string taxes = "0.00",
        string total = "60.00",
        string refundedAmount = "0.00",
        string outstandingBalance = "0.00",
        string trackingNumber = "",
        string trackingCompany = "",
        string trackingUrl = "") =>
        $"{orderNumber},{email},{createdAt},{financialStatus},{paidAt},{fulfillmentStatus},{fulfilledAt},{cancelledAt},{currency},{subtotal},{shipping},{taxes},{total},,0.00,{refundedAmount},{outstandingBalance},Shopify Payments,Standard,{trackingNumber},{trackingCompany},{trackingUrl},1,Gladiator Belt - A2,{subtotal},GLAD-A2,true,Alex Rivera,10 High St,London,GB,SW1A 1AA\n";
}
