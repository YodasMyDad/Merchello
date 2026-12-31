using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.DataSync.Release2142;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// An import never completes an order, delivers a shipment or records money that the file does not tell about. An order
/// export writes "fulfilled" for shipped orders too, and the columns below were added to tell the two apart.
/// </summary>
[Collection("Integration Tests")]
public class OrderStatusAndPaymentImportTests : IClassFixture<ServiceTestFixture>
{
    private const string FulfillmentsColumn = "Merchello:FulfillmentsJson";
    private static readonly string[] ColumnsOfThisRelease = ["Merchello:OrderStatus", "Merchello:AmountPaid", "Merchello:TrackingAtExport"];

    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public OrderStatusAndPaymentImportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData("this release")]
    [InlineData("earlier release")]
    [InlineData("without shipments")]
    public async Task AnEditedShippedOrder_StaysShipped_AndItsShipmentIsNotDelivered(string file)
    {
        var order = await SeedOrderAsync(OrderStatus.Shipped, paid: 100m, trackingNumbers: ["TRACK-1"]);
        var csv = await ExportAsync(file);
        csv = CsvTestEditor.Edit(csv, "Name", "#1", "Payment Method", "Bank transfer");

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        var after = await LoadAsync("#1");
        after.Orders!.Single().Id.ShouldBe(order);
        after.Orders!.Single().Status.ShouldBe(OrderStatus.Shipped);
        var shipment = after.Orders!.Single().Shipments!.Single();
        (shipment.Status, shipment.TrackingNumber, shipment.ActualDeliveryDate).ShouldBe((ShipmentStatus.Shipped, "TRACK-1", null));
        after.Payments!.Single().Amount.ShouldBe(100m);
    }

    [Fact]
    public async Task AShippedOrderOfAnotherShop_IsImportedAsShipped()
    {
        await SeedOrderAsync(OrderStatus.Shipped, paid: 100m, trackingNumbers: ["TRACK-1"]);
        var csv = CsvTestEditor.Edit(await ExportAsync("this release"), "Name", "#1", "Name", "#2");

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        var order = (await LoadAsync("#2")).Orders!.Single();
        order.Status.ShouldBe(OrderStatus.Shipped);
        order.Shipments!.Single().Status.ShouldBe(ShipmentStatus.Shipped);
    }

    [Fact]
    public async Task AShippedOrder_IsCompleted_WhenTheFileSaysSo()
    {
        await SeedOrderAsync(OrderStatus.Shipped, paid: 100m, trackingNumbers: ["TRACK-1"]);
        var csv = CsvTestEditor.Edit(await ExportAsync("this release"), "Name", "#1", "Merchello:OrderStatus", "Completed");

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        (await LoadAsync("#1")).Orders!.Single().Status.ShouldBe(OrderStatus.Completed);
    }

    [Theory]
    [InlineData("this release", 40, 0)]
    [InlineData("earlier release", 0, 1)] // the file only says "partially paid"
    public async Task APartlyPaidOrderOfAnotherShop_IsNotImportedAsPaid(string file, decimal expectedPaid, int expectedWarnings)
    {
        await SeedOrderAsync(OrderStatus.ReadyToFulfill, paid: 40m);
        var csv = CsvTestEditor.Edit(await ExportAsync(file), "Name", "#1", "Name", "#2");

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Orders, csv);
        var run = await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        var invoice = await LoadAsync("#2");
        (invoice.Payments ?? []).Sum(p => p.Amount).ShouldBe(expectedPaid);
        (await IssueCodesAsync(run.Id)).Count(c => c == "order_paid_amount_unknown").ShouldBe(expectedWarnings);
        preview.DryRunPreview!.Warnings.Count(w => w.Contains("without a payment")).ShouldBe(expectedWarnings);
    }

    [Theory]
    [InlineData("this release")]
    [InlineData("earlier release")]
    public async Task AnOrderWhoseTotalWentUpAfterTheExport_GetsNoPaymentForTheDifference(string file)
    {
        await SeedOrderAsync(OrderStatus.ReadyToFulfill, paid: 100m);
        var csv = await ExportAsync(file);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Invoices.SingleAsync()).Total = 130m;
            await db.SaveChangesAsync();
        }

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        (await LoadAsync("#1")).Payments!.Single().Amount.ShouldBe(100m);
    }

    [Theory]
    [InlineData(PaymentType.PartialRefund, 100, 30, "this release")]
    [InlineData(PaymentType.PartialRefund, 100, 30, "earlier release")]
    [InlineData(PaymentType.PartialRefund, 40, 10, "this release")]
    [InlineData(PaymentType.PartialRefund, 40, 10, "earlier release")]
    [InlineData(PaymentType.Chargeback, 100, 100, "this release")]
    [InlineData(PaymentType.Chargeback, 100, 100, "earlier release")]
    public async Task AnEditedOrderWithARefund_GetsNoPaymentAndNoSecondRefund(PaymentType refundType, decimal paid, decimal refunded, string file)
    {
        await SeedOrderAsync(OrderStatus.ReadyToFulfill, paid, refund: (refundType, refunded));
        var csv = CsvTestEditor.Edit(await ExportAsync(file), "Name", "#1", "Payment Method", "Bank transfer");

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        (await LoadAsync("#1")).Payments!.Select(p => (p.PaymentType, p.Amount)).ShouldBe(
            [(PaymentType.Payment, paid), (refundType, -refunded)], ignoreOrder: true);
    }

    [Fact]
    public async Task AnOrderInACurrencyWithThreeDecimals_ComesBackWithTheSameAmounts_AndPaid()
    {
        await SeedOrderAsync(OrderStatus.ReadyToFulfill, paid: 2.469m);
        await using (var db = _fixture.CreateDbContext())
        {
            var seeded = await db.Invoices.Include(i => i.Payments).Include(i => i.Orders!).ThenInclude(o => o.LineItems).SingleAsync();
            (seeded.CurrencyCode, seeded.SubTotal, seeded.AdjustedSubTotal, seeded.Tax, seeded.Total) = ("KWD", 2.468m, 2.468m, 0.001m, 2.469m);
            seeded.Orders!.Single().LineItems!.Single().Amount = 1.234m;
            seeded.Payments!.Single().CurrencyCode = "KWD";
            await db.SaveChangesAsync();
        }

        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Orders), "Name", "#1", "Name", "#2");
        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        var invoice = await LoadAsync("#2");
        (invoice.SubTotal, invoice.Tax, invoice.Total).ShouldBe((2.468m, 0.001m, 2.469m));
        _fixture.GetService<IPaymentService>().CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = invoice.Payments!,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        }).Status.ShouldBe(InvoicePaymentStatus.Paid);
    }

    [Fact]
    public async Task ALocationThatTwoWarehousesHave_IsAnError_UntilItIsMapped()
    {
        await SeedOrderAsync(OrderStatus.ReadyToFulfill, paid: 100m);
        var builder = _fixture.CreateDataBuilder();
        var second = builder.CreateWarehouse("Depot");
        builder.CreateWarehouse("Depot");
        await builder.SaveChangesAsync();
        var csv = CsvTestEditor.Edit(await ExportAsync("this release"), "Name", "#1", "Name", "#2");
        // Exports have no such column, other systems do
        csv = CsvTestEditor.Edit(csv, "Name", "#2", "Source", "Depot").Replace("\"Source\"", "\"Location\"");

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Orders, csv);
        var run = await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        (preview.DryRunPreview!.WillCreateCount, preview.DryRunPreview.WillSkipCount).ShouldBe((0, 1));
        (run.ItemsCreated, run.ItemsSkipped).ShouldBe((0, 1));
        (await IssueCodesAsync(run.Id)).ShouldContain("order_location_ambiguous");

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv, o => o.LocationWarehouseMap["Depot"] = second.Id);
        (await LoadAsync("#2")).Orders!.Single().WarehouseId.ShouldBe(second.Id);
    }

    [Fact]
    public async Task ATrackingNumberThatFitsTwoShipments_IsAnError()
    {
        await SeedOrderAsync(OrderStatus.Shipped, paid: 100m, trackingNumbers: [null, null]);
        var csv = CsvTestEditor.WithoutColumns(await ExportAsync("this release"), FulfillmentsColumn);
        csv = CsvTestEditor.Edit(csv, "Name", "#1", "Tracking Number", "NEW-1");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Orders, csv);
        var run = await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        (preview.DryRunPreview!.WillUpdateCount, preview.DryRunPreview.WillSkipCount).ShouldBe((0, 1));
        (run.ItemsUpdated, run.ItemsSkipped).ShouldBe((0, 1));
        (await IssueCodesAsync(run.Id)).ShouldContain("order_shipment_ambiguous");
    }

    [Fact]
    public async Task ATrackingNumberFilledInForOneOfTwoShipments_GoesToThatShipment()
    {
        await SeedOrderAsync(OrderStatus.Shipped, paid: 100m, trackingNumbers: [null, "KEEP"]);
        await using var db = _fixture.CreateDbContext();
        var empty = await db.Shipments.AsNoTracking().SingleAsync(s => s.TrackingNumber == null);
        var csv = await ExportAsync("this release");
        var json = System.Text.Json.Nodes.JsonNode.Parse(CsvTestEditor.Cell(csv, "Name", "#1", FulfillmentsColumn))!.AsArray();
        var entry = json.Single(e => string.IsNullOrEmpty(e!["trackingNumber"]?.ToString()))!;
        entry["trackingNumber"] = "NEW-1";

        await _runner.ImportAsync(DataSyncEntityType.Orders, CsvTestEditor.Edit(csv, "Name", "#1", FulfillmentsColumn, json.ToJsonString()));

        var shipments = await db.Shipments.AsNoTracking().ToListAsync();
        shipments.Select(s => s.TrackingNumber).ShouldBe(["NEW-1", "KEEP"], ignoreOrder: true);
        shipments.Single(s => s.TrackingNumber == "NEW-1").Id.ShouldBe(empty.Id);
    }

    [Theory]
    [InlineData(OrderStatus.Pending)]
    [InlineData(OrderStatus.OnHold)]
    [InlineData(OrderStatus.AwaitingStock)]
    [InlineData(OrderStatus.Processing)]
    [InlineData(OrderStatus.FulfilmentFailed)]
    [InlineData(OrderStatus.ReadyToFulfill)]
    public async Task APaidOrder_KeepsItsStatus_AndIsImportedWithItInAnotherShop(OrderStatus status)
    {
        await SeedOrderAsync(status, paid: 100m);
        var csv = CsvTestEditor.Edit(await ExportAsync("this release"), "Name", "#1", "Shipping Method", "Courier");
        var oldCsv = CsvTestEditor.WithoutColumns(csv, ColumnsOfThisRelease);

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);
        await _runner.ImportAsync(DataSyncEntityType.Orders, oldCsv);
        await _runner.ImportAsync(DataSyncEntityType.Orders, CsvTestEditor.Edit(csv, "Name", "#1", "Name", "#2"));

        (await LoadAsync("#1")).Orders!.Single().Status.ShouldBe(status);
        var copy = (await LoadAsync("#2")).Orders!.Single();
        copy.Status.ShouldBe(status);
        (copy.ProtectedExtendedDataJson?.Contains("\"HoldPlacedBy\":\"Staff\"") == true).ShouldBe(status == OrderStatus.OnHold);
    }

    [Theory]
    [InlineData("this release", 0)]
    [InlineData("earlier release", 1)] // it does not say if the order was on hold
    public async Task APaidOrderOfAnotherShop_IsReadyToFulfill_AndToldWhenTheFileDoesNotNameTheStatus(string file, int expectedWarnings)
    {
        await SeedOrderAsync(OrderStatus.ReadyToFulfill, paid: 100m);
        var csv = CsvTestEditor.Edit(await ExportAsync(file), "Name", "#1", "Name", "#2");

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Orders, csv);
        var run = await _runner.RunAsync(preview);

        (await LoadAsync("#2")).Orders!.Single().Status.ShouldBe(OrderStatus.ReadyToFulfill);
        preview.DryRunPreview!.Warnings.Count(w => w.Contains("on hold or waiting for stock")).ShouldBe(expectedWarnings);
        (await IssueCodesAsync(run.Id)).Count(c => c == "order_status_unknown").ShouldBe(expectedWarnings);
    }

    [Theory]
    [InlineData(OrderStatus.PartiallyShipped, "this release")]
    [InlineData(OrderStatus.PartiallyShipped, "earlier release")]
    [InlineData(OrderStatus.Shipped, "this release")]
    [InlineData(OrderStatus.ReadyToFulfill, "this release")]
    public async Task AHoldPlacedAfterTheExport_StaysOn(OrderStatus status, string file)
    {
        await SeedOrderAsync(status, paid: 100m, trackingNumbers: status == OrderStatus.ReadyToFulfill ? null : ["TRACK-1"]);
        var csv = await ExportAsync(file);
        await using (var db = _fixture.CreateDbContext())
        {
            var order = await db.Orders.SingleAsync();
            OrderHoldState.SetStatus(order, OrderStatus.OnHold);
            await db.SaveChangesAsync();
        }

        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        var preview = await _runner.PreviewAsync(DataSyncEntityType.Orders, csv);
        var run = await _runner.RunAsync(preview);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));

        // Every release wrote that an order was sent. Only this release writes the other statuses.
        var (code, text) = status == OrderStatus.ReadyToFulfill ? ("order_status_kept", "The status was kept") : ("order_hold_kept", "The hold was kept");
        var isTold = status != OrderStatus.ReadyToFulfill || file == "this release";
        (await IssueCodesAsync(run.Id)).Contains(code).ShouldBe(isTold);
        preview.DryRunPreview!.Warnings.Any(w => w.Contains(text)).ShouldBe(isTold);
    }

    /// <summary>
    /// The unedited file, after somebody held the order or its fulfilment failed.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(OrderStatus.OnHold)]
    [InlineData(OrderStatus.FulfilmentFailed)]
    public async Task AnUneditedFile_ImportedTwice_KeepsEveryStatus(OrderStatus? later)
    {
        List<string> problems = [];
        foreach (var status in Enum.GetValues<OrderStatus>().Where(s => s != OrderStatus.Cancelled))
        foreach (var file in new[] { "this release", "2.14.2" })
        {
            _fixture.ResetDatabase();
            await SeedOrderAsync(status, paid: 100m, trackingNumbers: status is OrderStatus.Shipped or OrderStatus.Completed or OrderStatus.PartiallyShipped ? ["T1"] : null);
            var csv = await ExportAsync(file);
            if (later is { } next)
            {
                await using var db = _fixture.CreateDbContext();
                OrderHoldState.SetStatus(await db.Orders.SingleAsync(), next);
                await db.SaveChangesAsync();
            }

            var before = await DatabaseSnapshot.CaptureAsync(_fixture);
            foreach (var mode in new[] { DataSyncUpdateMode.PatchNonEmpty, DataSyncUpdateMode.CreateAndUpdate, DataSyncUpdateMode.CreateAndUpdate })
            {
                await _runner.ImportAsync(DataSyncEntityType.Orders, csv, o => o.UpdateMode = mode);
                problems.AddRange(before.DifferencesTo(await DatabaseSnapshot.CaptureAsync(_fixture)).Select(d => $"{status}, {file}, {mode}: {d}"));
            }
        }

        problems.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Tracking Number", "CORRECTED")]
    [InlineData("Tracking Company", "UPS")]
    [InlineData("Tracking URL", "https://example.com/t/1")]
    public async Task AnEditedTrackingCell_IsImported_AlsoNextToTheJsonColumn(string column, string value)
    {
        await SeedOrderAsync(OrderStatus.Shipped, paid: 100m, trackingNumbers: ["TRACK-1", "TRACK-2"]);
        var csv = CsvTestEditor.Edit(await ExportAsync("this release"), "Name", "#1", column, value);
        var edited = CsvTestEditor.Cell(await ExportAsync("this release"), "Name", "#1", "Tracking Number");

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);
        await _runner.ImportAsync(DataSyncEntityType.Orders, CsvTestEditor.Edit(csv, "Name", "#1", "Name", "#2"));

        foreach (var number in new[] { "#1", "#2" })
        {
            var shipments = (await LoadAsync(number)).Orders!.Single().Shipments!.ToList();
            shipments.Count.ShouldBe(2);
            var shipment = shipments.Single(s => new[] { s.TrackingNumber, s.Carrier, s.TrackingUrl }.Contains(value));
            shipments.Single(s => s != shipment).TrackingNumber.ShouldBe(edited == "TRACK-1" ? "TRACK-2" : "TRACK-1");
        }
    }

    [Fact]
    public async Task AnEditedTrackingCell_IsToldWhenTheImportOnlyFillsInWhatIsEmpty()
    {
        await SeedOrderAsync(OrderStatus.Shipped, paid: 100m, trackingNumbers: ["TRACK-1"]);
        var csv = CsvTestEditor.Edit(await ExportAsync("this release"), "Name", "#1", "Tracking Number", "CORRECTED");

        var run = await _runner.ImportAsync(DataSyncEntityType.Orders, csv, o => o.UpdateMode = DataSyncUpdateMode.PatchNonEmpty);

        (await LoadAsync("#1")).Orders!.Single().Shipments!.Single().TrackingNumber.ShouldBe("TRACK-1");
        (await IssueCodesAsync(run.Id)).ShouldContain("order_tracking_kept");
    }

    [Fact]
    public async Task ParcelsThatListTheirItems_GoToTheShipmentWithThoseItems()
    {
        await SeedUntrackedLacesAsync();

        await _runner.ImportAsync(DataSyncEntityType.Orders, ShopifyParcels(
            Parcel("1", "BOOTS", "BOOT", 2), Parcel("2", "LACES", "LACE", 4)));

        var shipments = (await LoadAsync("#1")).Orders!.Single().Shipments!;
        shipments.Select(s => $"{s.TrackingNumber}: {string.Join('+', s.LineItems.Select(l => $"{l.Quantity} {l.Sku}"))}")
            .ShouldBe(["BOOTS: 2 BOOT", "LACES: 4 LACE"], ignoreOrder: true);
    }

    [Fact]
    public async Task ParcelsWithoutItems_ThatFitTheSameShipment_AreAnError()
    {
        await SeedUntrackedLacesAsync();
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var run = await _runner.ImportAsync(DataSyncEntityType.Orders, ShopifyParcels(Parcel("1", "BOOTS"), Parcel("2", "LACES")));

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        (await IssueCodesAsync(run.Id)).ShouldContain("order_shipment_ambiguous");
    }

    [Theory]
    [InlineData("50", 50, 1)] // the file does not say if the refund counts in the balance
    [InlineData("0", 100, 0)]
    [InlineData("", 100, 0)]
    public async Task ANewShopifyOrder_PartlyRefunded_IsNotImportedAsPaidInFullWhenABalanceIsOpen(string balance, decimal expectedPaid, int expectedWarnings)
    {
        var builder = _fixture.CreateDataBuilder();
        builder.CreateWarehouse("Main");
        await builder.SaveChangesAsync();
        var csv = "Name,Id,Email,Financial Status,Fulfillment Status,Total,Outstanding Balance,Refunded Amount,Lineitem quantity,Lineitem name,Lineitem price\r\n" +
                  $"#9,55,buyer@example.com,partially_refunded,unfulfilled,100,{balance},20,1,Boot,100\r\n";

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Orders, csv);
        var run = await _runner.RunAsync(preview);

        (await LoadAsync("#9")).Payments!.Select(p => p.Amount).ShouldBe([expectedPaid, -20m], ignoreOrder: true);
        (await IssueCodesAsync(run.Id)).Count(c => c == "order_paid_amount_unknown").ShouldBe(expectedWarnings);
        preview.DryRunPreview!.Warnings.Count(w => w.Contains("outstanding balance")).ShouldBe(expectedWarnings);
    }

    /// <summary>
    /// An import is refused until one store is chosen. The default store has the orders without a store, from before there
    /// were several, and the ones with its ID, so it can have a number twice.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANumberThatTwoOrdersHave_NeverChangesTheWrongOne(bool isSameStore)
    {
        var (store, other) = await SeedStoresAsync();
        var orderId = await SeedOrderAsync(OrderStatus.Shipped, paid: 100m, trackingNumbers: ["TRACK-1"]);
        var csv = CsvTestEditor.Edit(await ExportAsync("this release"), "Name", "#1", "Tracking Number", "CORRECTED");
        await SeedOrderAsync(OrderStatus.Shipped, paid: 100m, trackingNumbers: ["TRACK-1"], storeId: isSameStore ? store : other);
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        using var scope = _fixture.GetService<IStoreContext>().BeginScope(store, "store-a", isDefaultStore: true, isMultiStoreActive: true);
        var preview = await _runner.PreviewAsync(DataSyncEntityType.Orders, csv);
        var run = await _runner.RunAsync(preview);

        (preview.DryRunPreview!.WillUpdateCount, preview.DryRunPreview.WillSkipCount).ShouldBe(isSameStore ? (0, 1) : (1, 0));
        (await IssueCodesAsync(run.Id)).Contains("order_number_ambiguous").ShouldBe(isSameStore);
        if (isSameStore)
        {
            before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
            return;
        }

        await using var db = _fixture.CreateDbContext();
        var numbers = await db.Shipments.AsNoTracking().Select(s => new { s.OrderId, s.TrackingNumber }).ToListAsync();
        numbers.Single(s => s.TrackingNumber == "CORRECTED").OrderId.ShouldBe(orderId);
        numbers.Count(s => s.TrackingNumber == "TRACK-1").ShouldBe(1);
    }

    private async Task<(Guid Default, Guid Other)> SeedStoresAsync()
    {
        var store = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-a", StoreName = "A", IsActive = true, IsDefault = true };
        var other = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", StoreName = "B", IsActive = true, SortOrder = 1 };
        await using var db = _fixture.CreateDbContext();
        db.MerchelloStores.AddRange(store, other);
        await db.SaveChangesAsync();
        return (store.Id, other.Id);
    }

    /// <summary>
    /// The second import of a file must not undo the first.
    /// </summary>
    [Theory]
    [InlineData("this release", "Tracking Number", "CORRECTED", 1)]
    [InlineData("this release", "Tracking Number", "CORRECTED", 2)]
    [InlineData("this release", "Tracking Company", "UPS", 1)]
    [InlineData("this release", "Tracking URL", "https://example.com/new", 1)]
    [InlineData("this release", "Merchello:FulfillmentsJson", "CORRECTED", 1)]
    [InlineData("this release", "Merchello:FulfillmentsJson", "CORRECTED", 2)]
    [InlineData("2.14.2", "Tracking Number", "CORRECTED", 1)]
    [InlineData("2.14.2", "Tracking Number", "CORRECTED", 2)]
    [InlineData("2.14.2", "Tracking Company", "UPS", 1)]
    public async Task EditedTracking_StaysWhenTheFileIsImportedAgain(string release, string column, string value, int shipments)
    {
        await SeedOrderAsync(OrderStatus.Shipped, paid: 100m, trackingNumbers: Enumerable.Range(1, shipments).Select(i => (string?)$"T{i}").ToArray());
        var csv = await ExportAsync(release);
        var cell = column.StartsWith("Merchello") ? CsvTestEditor.Cell(csv, "Name", "#1", column).Replace("T1", value) : value;
        csv = CsvTestEditor.Edit(csv, "Name", "#1", column, cell);

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);
        var once = await DatabaseSnapshot.CaptureAsync(_fixture);
        for (var i = 0; i < 2; i++)
        {
            await _runner.ImportAsync(DataSyncEntityType.Orders, csv);
            once.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        }

        await using var db = _fixture.CreateDbContext();
        var saved = await db.Shipments.AsNoTracking().ToListAsync();
        saved.Count.ShouldBe(shipments);
        saved.Count(s => s.TrackingNumber == value || s.Carrier == value || s.TrackingUrl == value).ShouldBe(1);
    }

    /// <summary>
    /// A file of 2.14.2 does not say what it exported, so an edit in its JSON column cannot be told from the second import
    /// of an edited column.
    /// </summary>
    [Theory]
    [InlineData("this release", "ONE", "TWO", "order_tracking_ambiguous")]
    [InlineData("2.14.2", "ONE", "TWO", "order_tracking_ambiguous")]
    [InlineData("2.14.2", "T1", "TWO", "order_tracking_unclear")]
    public async Task TrackingThatIsDifferentInBothColumns_ChangesNothing_AndIsTold(string release, string cell, string json, string expectedIssue)
    {
        const string jsonColumn = "Merchello:FulfillmentsJson";
        await SeedOrderAsync(OrderStatus.Shipped, paid: 100m, trackingNumbers: ["T1"]);
        var csv = await ExportAsync(release);
        csv = CsvTestEditor.Edit(csv, "Name", "#1", jsonColumn, CsvTestEditor.Cell(csv, "Name", "#1", jsonColumn).Replace("T1", json));
        csv = CsvTestEditor.Edit(csv, "Name", "#1", "Tracking Number", cell);
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        foreach (var mode in new[] { DataSyncUpdateMode.PatchNonEmpty, DataSyncUpdateMode.CreateAndUpdate })
        {
            var preview = await _runner.PreviewAsync(DataSyncEntityType.Orders, csv, o => o.UpdateMode = mode);
            var run = await _runner.RunAsync(preview);

            before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
            (await IssueCodesAsync(run.Id)).ShouldContain(expectedIssue);
            preview.DryRunPreview!.Warnings.ShouldContain(w => w.Contains("Merchello:FulfillmentsJson"));
        }
    }

    [Theory]
    [InlineData("this release", DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData("2.14.2", DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData("this release", DataSyncUpdateMode.PatchNonEmpty)]
    public async Task ACorrectionInTheShopAfterTheExport_AddsNoParcel(string release, DataSyncUpdateMode mode)
    {
        await SeedOrderAsync(OrderStatus.Shipped, paid: 100m, trackingNumbers: ["T1", "T2"]);
        var csv = await ExportAsync(release);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Shipments.SingleAsync(s => s.TrackingNumber == "T1")).TrackingNumber = "SHOP";
            await db.SaveChangesAsync();
        }

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv, o => o.UpdateMode = mode);

        await using var after = _fixture.CreateDbContext();
        (await after.Shipments.CountAsync()).ShouldBe(2);
    }

    [Theory]
    [InlineData(false, "Tracking Number", "T1", "Boot", null)]
    [InlineData(false, "Tracking Number", "T1", "OTHER", null)]
    [InlineData(false, "Tracking URL", "https://t.example.com/1", null, null)]
    [InlineData(false, "Tracking URL", "https://t.example.com/1", "OTHER", null)]
    [InlineData(false, "Tracking URL", "https://t.example.com/1", "OTHER", "Another name")]
    [InlineData(true, "Tracking URL", "https://t.example.com/1", "OTHER", null)]
    [InlineData(true, "Tracking URL", "https://t.example.com/1", "OTHER", "Another name")]
    [InlineData(false, "Tracking Company", "DHL", "OTHER", null)]
    [InlineData(false, "Tracking Company", "DHL", "OTHER", "Another name")]
    [InlineData(true, "Tracking Company", "DHL", "OTHER", "Another name")]
    public async Task TrackingAddedToAnOrderWithoutShipments_AddsOneParcel(bool isOld, string column, string value, string? sku, string? name)
    {
        await SeedOrderAsync(OrderStatus.ReadyToFulfill, paid: 100m);
        var (headers, rows) = CsvTestEditor.Read(isOld ? await Release2142Orders.ExportAsync(_fixture) : await _runner.ExportAsync(DataSyncEntityType.Orders));
        rows[0][column] = value;
        rows[0]["Fulfillment Status"] = "fulfilled";
        rows[0]["Lineitem sku"] = sku ?? rows[0]["Lineitem sku"];
        rows[0]["Lineitem name"] = name ?? rows[0]["Lineitem name"];
        var csv = CsvTestEditor.Write(headers, rows);

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);
        var once = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        await using var db = _fixture.CreateDbContext();
        (await db.Shipments.CountAsync()).ShouldBe(1);
        once.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task ADamagedTrackingAtExportCell_ChangesNothing(string cell)
    {
        const string column = "Merchello:TrackingAtExport";
        await new OrderImportSafetyTests(_fixture).SeedAsync();
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(DataSyncEntityType.Orders));
        rows.Where(r => r[column].Length > 0).ToList().ForEach(r => r[column] = cell);
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        await _runner.ImportAsync(DataSyncEntityType.Orders, CsvTestEditor.Write(headers, rows));

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task ThePreviewOfABigFile_NeedsNoMoreQueriesThanThatOfASmallOne()
    {
        await SeedOrderAsync(OrderStatus.Shipped, paid: 100m);
        var small = await ImportNewOrdersAsync(5);
        var big = await ImportNewOrdersAsync(450);

        (await CountPreviewQueriesAsync(big)).ShouldBe(await CountPreviewQueriesAsync(small));

        async Task<string> ImportNewOrdersAsync(int count)
        {
            const string header = "Name,Email,Financial Status,Paid at,Fulfillment Status,Currency,Subtotal,Total,Lineitem quantity,Lineitem name,Lineitem price,Lineitem sku,Created at\n";
            var csv = header + string.Concat(Enumerable.Range(0, count).Select(i =>
                $"#{count}-{i},c{i}@example.com,paid,2026-01-02 10:00:00 +0000,unfulfilled,GBP,10,10,1,Boot,10,BOOT,2026-01-02 10:00:00 +0000\n"));
            (await _runner.ImportAsync(DataSyncEntityType.Orders, csv)).ItemsCreated.ShouldBe(count);
            return csv;
        }

        async Task<int> CountPreviewQueriesAsync(string csv)
        {
            using var counter = new QueryCounter();
            await _runner.PreviewAsync(DataSyncEntityType.Orders, csv);
            return counter.Count;
        }
    }

    /// <summary>
    /// Things happen in the shop between the export and the import. A file that nobody edited in a money column never
    /// moves money.
    /// </summary>
    [Fact]
    public async Task AFileFromBeforeSomethingHappened_NeverMovesMoney()
    {
        List<string> problems = [];
        for (var seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed);
            _fixture.ResetDatabase();
            var paid = new[] { 0m, 40m, 33.33m, 100m }[random.Next(4)];
            var status = Enum.GetValues<OrderStatus>()[random.Next(10)];
            var isShipped = status is OrderStatus.Shipped or OrderStatus.Completed or OrderStatus.PartiallyShipped;
            await SeedOrderAsync(status, paid,
                isShipped ? Enumerable.Range(0, random.Next(1, 3)).Select(i => random.Next(2) == 0 ? $"T{i}" : null).ToArray() : null,
                paid > 0m && random.Next(3) == 0 ? (PaymentType.PartialRefund, 10m) : null);
            var csv = await ExportAsync(random.Next(2) == 0 ? "this release" : "earlier release");
            for (var n = random.Next(4); n > 0; n--)
            {
                await using var db = _fixture.CreateDbContext();
                var invoice = await db.Invoices.Include(i => i.Orders).Include(i => i.Payments).SingleAsync();
                switch (random.Next(5))
                {
                    case 0: invoice.Total += 25m; break;
                    case 1: invoice.Total -= 15m; break;
                    case 2: AddPayment(20m, PaymentType.Payment); break;
                    case 3 when invoice.Payments!.Sum(p => p.Amount) >= 5m: AddPayment(-5m, PaymentType.PartialRefund); break;
                    default: invoice.Orders!.First().Status = OrderStatus.OnHold; break;
                }

                await db.SaveChangesAsync();

                void AddPayment(decimal amount, PaymentType type) => db.Payments.Add(new Payment
                {
                    Id = Guid.NewGuid(), InvoiceId = invoice.Id, Amount = amount, CurrencyCode = invoice.CurrencyCode,
                    PaymentSuccess = true, PaymentType = type, PaymentProviderAlias = "x"
                });
            }

            csv = random.Next(2) == 0 ? CsvTestEditor.Edit(csv, "Name", "#1", "Shipping Method", "Courier") : csv;
            var before = await MoneyAsync();
            await _runner.ImportAsync(DataSyncEntityType.Orders, csv);
            await _runner.ImportAsync(DataSyncEntityType.Orders, csv);
            if (await MoneyAsync() is var after && after != before)
            {
                problems.Add($"seed {seed}: {before} -> {after}");
            }
        }

        problems.ShouldBeEmpty();

        async Task<string> MoneyAsync() =>
            string.Join(' ', (await LoadAsync("#1")).Payments!.Select(p => p.Amount).Order().Select(a => a.ToString("0.##")));
    }

    /// <summary>
    /// An order of boots and laces, of which the laces were sent without a tracking number.
    /// </summary>
    private async Task SeedUntrackedLacesAsync()
    {
        var orderId = await SeedOrderAsync(OrderStatus.PartiallyShipped, paid: 100m);
        await using var db = _fixture.CreateDbContext();
        var order = await db.Orders.Include(o => o.LineItems).SingleAsync(o => o.Id == orderId);
        order.LineItems!.Single().Sku = "BOOT";
        var laces = Merchello.Core.Accounting.Factories.LineItemFactory.CreateShipmentTrackingLineItem(order.LineItems!.Single(), 4);
        (laces.Id, laces.OrderId, laces.Sku, laces.Name) = (Guid.NewGuid(), orderId, "LACE", "Lace");
        db.LineItems.Add(laces);
        db.Shipments.Add(new Shipment
        {
            Id = Guid.NewGuid(), OrderId = orderId, WarehouseId = order.WarehouseId, Status = ShipmentStatus.Shipped,
            ShippedDate = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
            LineItems = [Merchello.Core.Accounting.Factories.LineItemFactory.CreateShipmentTrackingLineItem(laces, 4)]
        });
        await db.SaveChangesAsync();
    }

    private static object Parcel(string id, string trackingNumber, string? sku = null, int quantity = 0) => new
    {
        externalId = $"gid://{id}",
        trackingNumber,
        items = sku == null ? [] : new[] { new { sku, name = sku, quantity } }
    };

    private static string ShopifyParcels(params object[] parcels) =>
        "Name,Id,Email,Financial Status,Fulfillment Status,Total,Merchello:FulfillmentsJson,Lineitem quantity,Lineitem name,Lineitem price,Lineitem sku\r\n" +
        $"#1,55,buyer@example.com,paid,fulfilled,100,\"{System.Text.Json.JsonSerializer.Serialize(parcels).Replace("\"", "\"\"")}\",2,Boot,30,BOOT\r\n#1,,,,,,,4,Lace,10,LACE\r\n";

    private async Task<string> ExportAsync(string file)
    {
        var csv = await _runner.ExportAsync(DataSyncEntityType.Orders);
        return file switch
        {
            "2.14.2" => await Release2142Orders.ExportAsync(_fixture),
            "earlier release" => CsvTestEditor.WithoutColumns(csv, ColumnsOfThisRelease),
            "without shipments" => CsvTestEditor.WithoutColumns(csv, [.. ColumnsOfThisRelease, FulfillmentsColumn]),
            _ => csv
        };
    }

    private async Task<Guid> SeedOrderAsync(
        OrderStatus status, decimal paid, string?[]? trackingNumbers = null, (PaymentType Type, decimal Amount)? refund = null, Guid? storeId = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(storeId == null ? "buyer@example.com" : "other@example.com");
        var warehouse = builder.CreateWarehouse("Main");
        var invoice = builder.CreateInvoice(customer.Email, 100m, customer);
        invoice.InvoiceNumber = "#1";
        invoice.StoreId = storeId;
        invoice.Source = new InvoiceSource { Type = Constants.InvoiceSources.Import };
        var order = builder.CreateOrder(invoice, warehouse, builder.CreateShippingOption("Standard", warehouse), status);
        builder.CreateLineItem(order, name: "Boot", quantity: 2, amount: 50m);
        builder.CreatePayment(invoice, paid, invoice.CurrencyCode);
        if (refund is var (type, amount))
        {
            builder.CreatePayment(invoice, -amount, invoice.CurrencyCode).PaymentType = type;
        }

        foreach (var (trackingNumber, index) in (trackingNumbers ?? []).Select((t, i) => (t, i)))
        {
            var shipment = builder.CreateShipment(order, warehouse, trackingNumber, "DHL");
            shipment.Status = ShipmentStatus.Shipped;
            shipment.ShippedDate = new DateTime(2026, 10, 1 + index, 9, 0, 0, DateTimeKind.Utc);
        }

        await builder.SaveChangesAsync();
        return order.Id;
    }

    private async Task<Invoice> LoadAsync(string number)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking()
            .Include(i => i.Payments)
            .Include(i => i.Orders!).ThenInclude(o => o.Shipments)
            .SingleAsync(i => i.InvoiceNumber == number);
    }

    private async Task<List<string>> IssueCodesAsync(Guid runId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DataSyncIssues.AsNoTracking().Where(i => i.RunId == runId).Select(i => i.Code).ToListAsync();
    }
}
