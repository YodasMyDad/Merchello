using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

[Collection("Integration Tests")]
public class OrderImportSafetyTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public OrderImportSafetyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty)]
    public async Task ExportThenImport_ChangesNothing(DataSyncUpdateMode mode)
    {
        var count = await SeedAsync();
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var csv = await _runner.ExportAsync(DataSyncEntityType.Orders);
        var preview = await _runner.PreviewAsync(DataSyncEntityType.Orders, csv, o => o.UpdateMode = mode);
        var run = await _runner.ImportAsync(DataSyncEntityType.Orders, csv, o => o.UpdateMode = mode);

        preview.DryRunPreview!.WillCreateCount.ShouldBe(0);
        preview.DryRunPreview.WillUpdateCount.ShouldBe(0);
        preview.DryRunPreview.WillSkipCount.ShouldBe(count);
        run.ItemsCreated.ShouldBe(0);
        run.ItemsUpdated.ShouldBe(0);
        run.ItemsSkipped.ShouldBe(count);
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task AnEditedOrderOfOurExport_IsStillUpdated_AndTheOthersAreNot()
    {
        await SeedAsync();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Orders);
        csv.ShouldContain("TRACK-1");
        var edited = csv.Replace("TRACK-1", "TRACK-NEW");

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Orders, edited);
        var run = await _runner.ImportAsync(DataSyncEntityType.Orders, edited);

        preview.DryRunPreview!.WillUpdateCount.ShouldBe(1);
        run.ItemsUpdated.ShouldBe(1);
        await using var db = _fixture.CreateDbContext();
        (await db.Shipments.AsNoTracking().CountAsync(s => s.TrackingNumber == "TRACK-NEW")).ShouldBe(1);
        (await db.Orders.AsNoTracking().CountAsync(o => o.Status == OrderStatus.PartiallyShipped)).ShouldBe(1);
    }

    [Fact]
    public async Task AnEditedPartiallyPaidOrder_GetsNoPaymentTheFileDoesNotMention()
    {
        await SeedAsync();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Orders);
        csv.ShouldContain("partially_paid");

        // A partially paid order of our export has no open balance, and another payment method is not a payment
        await _runner.ImportAsync(DataSyncEntityType.Orders, CsvTestEditor.Edit(csv, "Name", "#1002", "Payment Method", "Bank transfer"));

        await using var db = _fixture.CreateDbContext();
        (await db.Payments.AsNoTracking().Where(p => p.CurrencyCode == "EUR").ToListAsync()).ShouldHaveSingleItem().Amount.ShouldBe(40m);
    }

    [Theory]
    [InlineData("ten")]
    [InlineData("4O.00")]
    public async Task AnAmountPaidThatIsNotANumber_IsAnError_AndChangesNothing(string cell)
    {
        await SeedAsync();
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Orders), "Name", "#1002", "Merchello:AmountPaid", cell);
        csv = CsvTestEditor.Edit(csv, "Name", "#1002", "Financial Status", "paid");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Orders, csv);
        var run = await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        const string message = "the value in the column 'Merchello:AmountPaid' is not a number";
        preview.DryRunPreview!.Warnings.ShouldContain(w => w.Contains(message));
        await using var db = _fixture.CreateDbContext();
        var issue = await db.DataSyncIssues.AsNoTracking().SingleAsync(i => i.RunId == run.Id && i.Code == "order_paid_amount_invalid");
        issue.Message.ShouldStartWith($"Order '#1002': {message}");
        issue.RawValue.ShouldBe(cell);
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    /// <summary>
    /// Two products with one SKU, two with one name. A guess would give the line the cost and the tax group of the wrong one.
    /// </summary>
    [Fact]
    public async Task ALineThatFitsSeveralProducts_IsNotLinked_AndReported()
    {
        var builder = _fixture.CreateDataBuilder();
        builder.CreateWarehouse("Main");
        foreach (var (root, name, sku) in new[]
                 { ("Boot", "Brown", "SAME"), ("Shoe", "Black", "SAME"), ("Cap", "Cap", "CAP-1"), ("Cap", "Cap", "CAP-2"), ("Belt", "Belt", "BELT") })
        {
            builder.CreateProduct(name, builder.CreateProductRoot(root), 10m).Sku = sku;
        }

        await builder.SaveChangesAsync();
        const string csv =
            "Name,Email,Financial Status,Fulfillment Status,Currency,Total,Lineitem quantity,Lineitem name,Lineitem price,Lineitem sku\n" +
            "#1,a@example.com,paid,unfulfilled,GBP,50,1,Old name,10,SAME\n" +
            "#1,a@example.com,,,,,1,Shoe - Black,10,SAME\n" +
            "#1,a@example.com,,,,,1,Cap,10,\n" +
            "#1,a@example.com,,,,,1,Cap,10,CAP-2\n" +
            "#1,a@example.com,,,,,1,Belt,10,BELT\n";

        var run = await _runner.ImportAsync(DataSyncEntityType.Orders, csv);

        run.ItemsCreated.ShouldBe(1);
        await using var db = _fixture.CreateDbContext();
        var skus = await db.Products.AsNoTracking().ToDictionaryAsync(p => p.Id, p => $"{p.Name} {p.Sku}");
        var lines = await db.LineItems.AsNoTracking().Where(l => l.LineItemType == LineItemType.Product).ToListAsync();
        lines.Select(l => $"{l.Name} = {(l.ProductId is { } id ? skus[id] : "none")}").ShouldBe(
            ["Old name = none", "Shoe - Black = Black SAME", "Cap = none", "Cap = Cap CAP-2", "Belt = Belt BELT"], ignoreOrder: true);
        (await db.DataSyncIssues.AsNoTracking().Where(i => i.RunId == run.Id && i.Code == "order_product_ambiguous").Select(i => i.Message).ToListAsync()).ShouldBe(
        [
            "Several products have the SKU 'SAME', so 1 order line(s) were imported without a link to a product.",
            "Several products have the title 'Cap', so 1 order line(s) were imported without a link to a product."
        ], ignoreOrder: true);
    }

    internal async Task<int> SeedAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("buyer@example.com");
        var warehouse = builder.CreateWarehouse("Main");
        var option = builder.CreateShippingOption("Express, \"next\" day", warehouse);
        var number = 0;

        Invoice Add(OrderStatus status, bool isImported = true, decimal paid = 100m, string currency = "GBP")
        {
            var invoice = builder.CreateInvoice(customer.Email, 100m, customer);
            invoice.InvoiceNumber = $"#{1000 + ++number}";
            invoice.CurrencyCode = currency;
            invoice.StoreCurrencyCode = "USD";
            invoice.PricingExchangeRate = 1.23456789m;
            invoice.TotalInStoreCurrency = 123.46m;
            invoice.BillingAddress.Name = "O'Neil, \"Sam\"\nSuite 4";
            invoice.DateCreated = new DateTime(2025, 10, 26, 1, 30, 15, 123, DateTimeKind.Utc);
            if (isImported)
            {
                invoice.Source = new InvoiceSource { Type = Constants.InvoiceSources.Import };
            }

            var order = builder.CreateOrder(invoice, warehouse, option, status);
            order.ShippingServiceName = option.Name;
            builder.CreateLineItem(order, name: "Boot, \"40\"\nred", quantity: 3, amount: 12.5m);
            builder.CreateLineItem(order, name: "=Lace", quantity: 1, amount: 4.999m);
            if (paid > 0m)
            {
                builder.CreatePayment(invoice, paid, currency);
            }

            return invoice;
        }

        Add(OrderStatus.Pending, paid: 0m);
        Add(OrderStatus.ReadyToFulfill, paid: 40m, currency: "EUR");
        Add(OrderStatus.Completed);
        Add(OrderStatus.Shipped, isImported: false);

        // On its way: shipped, but not delivered and not completed
        var shipped = Add(OrderStatus.Shipped).Orders!.Single();
        var shipment = builder.CreateShipment(shipped, warehouse, "TRACK-1", "DHL, \"Express\"");
        shipment.Status = ShipmentStatus.Shipped;
        shipment.ShippedDate = new DateTime(2025, 10, 27, 9, 0, 0, DateTimeKind.Utc);

        var partial = Add(OrderStatus.PartiallyShipped).Orders!.Single();
        builder.CreateShipment(partial, warehouse, "TRACK-2A", "DHL").Status = ShipmentStatus.Preparing;
        builder.CreateShipment(partial, warehouse, "TRACK-2B", "UPS").Status = ShipmentStatus.Shipped;

        var cancelled = Add(OrderStatus.Cancelled, paid: 0m);
        cancelled.IsCancelled = true;
        cancelled.DateCancelled = new DateTime(2025, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        await builder.SaveChangesAsync();
        return number;
    }
}
