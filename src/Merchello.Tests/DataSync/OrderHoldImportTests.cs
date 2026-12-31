using System.Text.Json.Nodes;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.DataSync.Release2142;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Only the store that an order came from can end its hold with a file, because it records what really happened.
/// </summary>
[Collection("Integration Tests")]
public class OrderHoldImportTests : IClassFixture<ServiceTestFixture>
{
    private const string ShopifyHeader = "Name,Id,Email,Financial Status,Paid at,Fulfillment Status,Fulfilled at,Cancelled at,Currency,Total,Lineitem quantity,Lineitem name,Lineitem price,Tracking Number\r\n";
    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public OrderHoldImportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    public static TheoryData<string, string> FilesThatKeepTheHold()
    {
        string[] ownFiles =
        [
            "own, named Completed", "own, 2.14.2", "own, without its columns", "own, without its columns, with an Id", "own, with an Id", "own, few columns", "own, cancelled"
        ];
        var data = new TheoryData<string, string>();
        foreach (var origin in new[] { "shop", "import of an unknown source", "own export", "shopify" })
        {
            foreach (var file in ownFiles)
            {
                data.Add(origin, file);
            }

            if (origin != "shopify")
            {
                data.Add(origin, "shopify, fulfilled");
                data.Add(origin, "shopify, partial");
                data.Add(origin, "shopify, cancelled");
            }
        }

        data.Add("shopify", "shopify, of another order");
        return data;
    }

    [Theory]
    [MemberData(nameof(FilesThatKeepTheHold))]
    public async Task AFile_NeverEndsTheHoldOfAnOrder_ThatDidNotComeFromItsStore(string origin, string file)
    {
        await SeedHeldOrderAsync(origin);
        var csv = await CreateFileAsync(file);
        var before = await ReadAsync();

        foreach (var mode in new[] { DataSyncUpdateMode.PatchNonEmpty, DataSyncUpdateMode.CreateAndUpdate, DataSyncUpdateMode.CreateAndUpdate })
        {
            var preview = await _runner.PreviewAsync(DataSyncEntityType.Orders, csv, o => o.UpdateMode = mode);
            var run = await _runner.RunAsync(preview);

            var after = await ReadAsync();
            after.Order.Status.ShouldBe(OrderStatus.OnHold);
            after.Order.ProtectedExtendedDataJson.ShouldBe(before.Order.ProtectedExtendedDataJson);
            after.Invoice.IsCancelled.ShouldBeFalse();
            after.Order.Shipments.ShouldBeEmpty();
            var warning = (await IssuesAsync(run.Id)).Single(i => i.Code == "order_hold_kept");
            (warning.Severity, warning.Message.Contains("#1")).ShouldBe((DataSyncIssueSeverity.Warning, true));
            preview.DryRunPreview!.Warnings.ShouldContain(w => w.Contains("The hold was kept") && w.Contains("#1"));
        }
    }

    [Theory]
    [InlineData("shopify, fulfilled", OrderStatus.Completed)]
    [InlineData("shopify, partial", OrderStatus.PartiallyShipped)]
    [InlineData("shopify, cancelled", OrderStatus.Cancelled)]
    public async Task TheStoreOfAnOrder_EndsItsHold_AndTheResultSaysSo(string file, OrderStatus expected)
    {
        await SeedHeldOrderAsync("shopify");
        var csv = await CreateFileAsync(file);

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Orders, csv);
        var run = await _runner.RunAsync(preview);

        var (invoice, order) = await ReadAsync();
        (order.Status, order.ProtectedExtendedDataJson, invoice.IsCancelled).ShouldBe((expected, null, expected == OrderStatus.Cancelled));
        invoice.Notes.ShouldContain(n => n.Description!.Contains("The hold ended during an import") && n.Description.Contains(expected.ToString()) && !n.VisibleToCustomer);
        (await IssuesAsync(run.Id)).ShouldContain(i => i.Code == "order_hold_ended" && i.Message.Contains("#1"));
        preview.DryRunPreview!.Warnings.ShouldContain(w => w.Contains("so the hold ends") && w.Contains("#1"));

        var once = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);
        once.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task TheStoreOfAnOrder_EndsItsHold_DownloadLinksGetTheHeldTimeBack()
    {
        await SeedHeldOrderAsync("shopify");
        await using (var db = _fixture.CreateDbContext())
        {
            var order = await db.Orders.Include(o => o.Invoice).Include(o => o.LineItems).SingleAsync();
            var data = JsonNode.Parse(order.ProtectedExtendedDataJson!)!.AsObject();
            data["HoldDownloadsBlockedSinceUtc"] = DateTime.UtcNow.AddDays(-5).ToString("O");
            order.ProtectedExtendedDataJson = data.ToJsonString();
            db.DownloadLinks.Add(new DownloadLink
            {
                Id = Guid.NewGuid(),
                InvoiceId = order.InvoiceId,
                LineItemId = order.LineItems!.First().Id,
                CustomerId = order.Invoice!.CustomerId,
                MediaId = Guid.NewGuid().ToString(),
                FileName = "book.pdf",
                Token = Guid.NewGuid().ToString("N"),
                DateCreated = DateTime.UtcNow.AddDays(-6),
                ExpiresUtc = DateTime.UtcNow.AddDays(1)
            });
            await db.SaveChangesAsync();
        }

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Orders, await CreateFileAsync("shopify, fulfilled"));
        (await ReadTimeLeftAsync()).ShouldBe(TimeSpan.FromDays(1), TimeSpan.FromMinutes(5));

        await _runner.RunAsync(preview);
        (await ReadAsync()).Order.Status.ShouldBe(OrderStatus.Completed);
        (await ReadTimeLeftAsync()).ShouldBe(TimeSpan.FromDays(6), TimeSpan.FromMinutes(5));

        async Task<TimeSpan> ReadTimeLeftAsync()
        {
            await using var db = _fixture.CreateDbContext();
            return (await db.DownloadLinks.AsNoTracking().SingleAsync()).ExpiresUtc!.Value - DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Money, a parcel and a status were edited in the file, and somebody placed a hold after the export.
    /// </summary>
    [Fact]
    public async Task AHold_SurvivesOtherEditsInTheFile()
    {
        await SeedHeldOrderAsync("import of an unknown source", OrderStatus.PartiallyShipped);
        var csv = await _runner.ExportAsync(DataSyncEntityType.Orders);
        await HoldAsync();
        const string json = "Merchello:FulfillmentsJson";
        var parcels = CsvTestEditor.Cell(csv, "Name", "#1", json);
        foreach (var (column, value) in new[]
        {
            (json, parcels[..^1] + ",{\"trackingNumber\":\"T2\",\"status\":\"Delivered\",\"items\":[{\"sku\":null,\"name\":\"Boot\",\"quantity\":1}]}]"),
            ("Financial Status", "partially_refunded"), ("Refunded Amount", "10"), ("Merchello:OrderStatus", "Completed"), ("Fulfillment Status", "fulfilled")
        })
        {
            csv = CsvTestEditor.Edit(csv, "Name", "#1", column, value);
        }

        await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        var (_, order) = await ReadAsync();
        order.Status.ShouldBe(OrderStatus.OnHold);
        order.ProtectedExtendedDataJson!.ShouldContain("HoldPlacedBy");
    }

    private async Task<string> CreateFileAsync(string file)
    {
        if (file.StartsWith("shopify"))
        {
            var (id, status, cancelledAt) = file switch
            {
                "shopify, partial" => ("55", "partial", ""),
                "shopify, cancelled" => ("55", "unfulfilled", "2026-01-12T10:00:00Z"),
                "shopify, of another order" => ("56", "fulfilled", ""),
                _ => ("55", "fulfilled", "")
            };
            return ShopifyRow(id, status, cancelledAt);
        }

        string[] newColumns = ["Merchello:OrderStatus", "Merchello:AmountPaid", "Merchello:TrackingAtExport"];
        var csv = file == "own, 2.14.2" ? await Release2142Orders.ExportAsync(_fixture) : await _runner.ExportAsync(DataSyncEntityType.Orders);
        csv = CsvTestEditor.Edit(csv, "Name", "#1", "Fulfillment Status", "fulfilled");
        var stripped = CsvTestEditor.WithoutColumns(csv, [.. newColumns, "Merchello:FulfillmentsJson", "Shop Total"]);
        return file switch
        {
            "own, named Completed" => CsvTestEditor.Edit(csv, "Name", "#1", "Merchello:OrderStatus", "Completed"),
            "own, without its columns" => stripped,
            "own, without its columns, with an Id" => WithId(stripped),
            "own, with an Id" => WithId(csv),
            "own, few columns" => CsvTestEditor.OnlyColumns(csv, "Name", "Email", "Total", "Financial Status", "Fulfillment Status", "Lineitem name", "Lineitem price", "Lineitem quantity"),
            "own, cancelled" => CsvTestEditor.Edit(csv, "Name", "#1", "Cancelled at", "2026-01-12T10:00:00Z"),
            _ => csv
        };
    }

    private static string WithId(string csv)
    {
        var (headers, rows) = CsvTestEditor.Read(csv);
        rows.ForEach(r => r["Id"] = "55");
        return CsvTestEditor.Write([.. headers, "Id"], rows);
    }

    private static string ShopifyRow(string id, string fulfillmentStatus, string cancelledAt) =>
        ShopifyHeader + $"#1,{id},buyer@example.com,paid,2026-01-10T10:00:00Z,{fulfillmentStatus},{(fulfillmentStatus == "unfulfilled" ? "" : "2026-01-12T10:00:00Z")},{cancelledAt},USD,100,2,Boot,50,\r\n";

    private async Task SeedHeldOrderAsync(string origin, OrderStatus? withoutHold = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main");
        if (origin == "shopify")
        {
            await builder.SaveChangesAsync();
            await _runner.ImportAsync(DataSyncEntityType.Orders, ShopifyRow("55", "unfulfilled", ""));
            await HoldAsync();
            return;
        }

        var customer = builder.CreateCustomer("buyer@example.com");
        var invoice = builder.CreateInvoice(customer.Email, 100m, customer);
        invoice.InvoiceNumber = "#1";
        invoice.Source = new InvoiceSource { Type = origin == "shop" ? Constants.InvoiceSources.Web : Constants.InvoiceSources.Import };
        var order = builder.CreateOrder(invoice, warehouse, builder.CreateShippingOption("Standard", warehouse), withoutHold ?? OrderStatus.ReadyToFulfill);
        builder.CreateLineItem(order, name: "Boot", quantity: 2, amount: 50m);
        builder.CreatePayment(invoice, 100m, invoice.CurrencyCode);
        if (withoutHold != null)
        {
            var shipment = builder.CreateShipment(order, warehouse, "T1", "DHL");
            shipment.Status = ShipmentStatus.Shipped;
            shipment.ShippedDate = new DateTime(2026, 10, 1, 9, 0, 0, DateTimeKind.Utc);
        }

        await builder.SaveChangesAsync();
        if (origin == "own export")
        {
            var csv = await _runner.ExportAsync(DataSyncEntityType.Orders);
            await using var db = _fixture.CreateDbContext();
            await db.LineItems.ExecuteDeleteAsync();
            await db.Payments.ExecuteDeleteAsync();
            await db.Orders.ExecuteDeleteAsync();
            await db.Invoices.ExecuteDeleteAsync();
            await _runner.ImportAsync(DataSyncEntityType.Orders, csv);
        }

        if (withoutHold == null)
        {
            await HoldAsync();
        }
    }

    private async Task HoldAsync()
    {
        await using var db = _fixture.CreateDbContext();
        OrderHoldState.SetStatus(await db.Orders.SingleAsync(), OrderStatus.OnHold);
        await db.SaveChangesAsync();
    }

    private async Task<(Invoice Invoice, Order Order)> ReadAsync()
    {
        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().Include(i => i.Orders!).ThenInclude(o => o.Shipments).SingleAsync();
        return (invoice, invoice.Orders!.Single());
    }

    private async Task<List<DataSyncIssue>> IssuesAsync(Guid runId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DataSyncIssues.AsNoTracking().Where(i => i.RunId == runId).ToListAsync();
    }
}
