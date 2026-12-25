using Merchello.Core.DataSync.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Tests.DataSync.Release2142;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Rows about one record repeat some cells. When they have different values, nothing tells which one was edited: a second
/// import would take the other value. So the value stays, and the preview and the result say so.
/// </summary>
[Collection("Integration Tests")]
public class RowsThatDisagreeTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public RowsThatDisagreeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData("Shipping Option", "Tiered", false)]
    [InlineData("Min Delivery Days", "1", false)]
    [InlineData("Max Delivery Days", "9", true)]
    [InlineData("Next Day", "true", true)]
    [InlineData("Enabled", "false", false)]
    [InlineData("Fixed Cost", "3.00", false)]
    [InlineData("Provider", "ups", true)]
    [InlineData("Service Code", "X1", false)]
    public async Task AnEditInOneRowOfAShippingOption_ChangesNothing_AndInAllRowsItCounts(string column, string value, bool isOld)
    {
        await new ShippingImportSafetyTests(_fixture).SeedAsync();
        var csv = isOld ? await Release2142Shipping.ExportAsync(_fixture, "USD") : await _runner.ExportAsync(DataSyncEntityType.Shipping);
        var (headers, rows) = CsvTestEditor.Read(csv);
        var ofOption = rows.Where(r => r["Shipping Option"] == "Price").ToList();
        ofOption.Count.ShouldBe(2);
        ofOption[1][column] = value;
        if (column is "Fixed Cost" or "Service Code")
        {
            // A blank cell next to it is no other value
            ofOption[0][column] = "4";
        }

        await ShouldKeepAsync(DataSyncEntityType.Shipping, CsvTestEditor.Write(headers, rows), column);

        ofOption[0][column] = value;
        await ShouldChangeOnceAsync(DataSyncEntityType.Shipping, CsvTestEditor.Write(headers, rows));
    }

    [Theory]
    [InlineData("Phone", "555")]
    [InlineData("Note", "Other")]
    [InlineData("Tags", "x, y")]
    [InlineData("Accepts Email Marketing", "no")]
    [InlineData("Default Address Phone", "999")]
    public async Task ASecondRowForACustomer_WithAnotherValue_ChangesNothing(string column, string value)
    {
        await new CustomerImportSafetyTests(_fixture).SeedAsync();
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(DataSyncEntityType.Customers));
        var copy = new Dictionary<string, string>(rows.Single(r => r["Email"] == "plain@example.com")) { [column] = value };
        rows.Add(copy);

        await ShouldKeepAsync(DataSyncEntityType.Customers, CsvTestEditor.Write(headers, rows), column);
    }

    [Theory]
    [InlineData("On hand", "20")]
    [InlineData("Available", "20")]
    [InlineData("Tracked", "FALSE")]
    public async Task ASecondRowForTheSameStock_WithAnotherFigure_IsAnError(string column, string value)
    {
        await new InventoryImportSafetyTests(_fixture).SeedAwkwardStockAsync();
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(DataSyncEntityType.Inventory));
        var row = rows.Single(r => r["SKU"] == "OVERSOLD");
        rows.Add(new Dictionary<string, string>(row) { [column] = value });
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Inventory, CsvTestEditor.Write(headers, rows));
        var run = await _runner.RunAsync(preview);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        run.ErrorCount.ShouldBe(2);
        preview.DryRunPreview!.Warnings.ShouldContain(w => w.Contains("are about the same stock"));
    }

    [Fact]
    public async Task AnHsCodeEditedInOneRowOfAVariantWithTwoWarehouses_ChangesNothing_AndEachWarehouseKeepsItsTracking()
    {
        await new InventoryImportSafetyTests(_fixture).SeedAwkwardStockAsync();
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(DataSyncEntityType.Inventory));
        var ofVariant = rows.GroupBy(r => r["Merchello Variant ID"]).Single(g => g.Count() == 2).ToList();
        ofVariant.Select(r => r["Tracked"]).ShouldBe(["TRUE", "FALSE"], ignoreOrder: true);
        (ofVariant[0]["HS Code"], ofVariant[1]["HS Code"]) = ("111111", "222222");

        await ShouldKeepAsync(DataSyncEntityType.Inventory, CsvTestEditor.Write(headers, rows), "HS Code");

        ofVariant[0]["HS Code"] = "222222";
        await ShouldChangeOnceAsync(DataSyncEntityType.Inventory, CsvTestEditor.Write(headers, rows));
    }

    [Theory]
    [InlineData("Published", "Spam", "ok", "ok", ReviewStatus.Spam, false)]
    [InlineData("Published", "Published", "ok", "spam", ReviewStatus.Spam, false)]
    [InlineData("Published", "Hidden", "ok", "ok", ReviewStatus.Rejected, false)]
    [InlineData("Spam", "Published", "spam", "spam", ReviewStatus.Spam, true)]
    [InlineData("Spam", "Spam", "spam", "ok", ReviewStatus.Spam, true)]
    [InlineData("Spam", "Published", "spam", "ok", ReviewStatus.Approved, false)]
    public async Task TheTwoStatusColumnsOfAReview_AreReadTogether(string status, string newStatus, string curated, string newCurated, ReviewStatus expected, bool isTold)
    {
        await new ReviewImportSafetyTests(_fixture).SeedReviewsAsync();
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(DataSyncEntityType.Reviews));
        var row = rows.First(r => r["status"] == status && r["curated"] == curated);
        (row["status"], row["curated"]) = (newStatus, newCurated);
        var csv = CsvTestEditor.Write(headers, rows);

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Reviews, csv);
        var run = await _runner.RunAsync(preview);
        var once = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(DataSyncEntityType.Reviews, csv);

        once.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        await using var db = _fixture.CreateDbContext();
        var id = row["external_review_id"];
        var reviews = await db.ProductReviews.AsNoTracking().ToListAsync();
        reviews.Single(r => (r.ExternalReviewId ?? r.Id.ToString("N")) == id).Status.ShouldBe(expected);
        (await db.DataSyncIssues.AnyAsync(i => i.RunId == run.Id && i.Code == "review_status_unclear")).ShouldBe(isTold);
        preview.DryRunPreview!.Warnings.Any(w => w.Contains("change both")).ShouldBe(isTold);
    }

    [Fact]
    public async Task APictureAddedToAReview_IsAddedOnce()
    {
        await new ReviewImportSafetyTests(_fixture).SeedReviewsAsync();
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(DataSyncEntityType.Reviews));
        rows.First(r => r["picture_urls"].Length == 0 && r["status"] == "Published")["picture_urls"] = "https://pictures.example.com/new.jpg";

        await ShouldChangeOnceAsync(DataSyncEntityType.Reviews, CsvTestEditor.Write(headers, rows));
    }

    private async Task ShouldKeepAsync(DataSyncEntityType type, string csv, string column)
    {
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        foreach (var mode in new[] { DataSyncUpdateMode.PatchNonEmpty, DataSyncUpdateMode.CreateAndUpdate, DataSyncUpdateMode.CreateAndUpdate })
        {
            var preview = await _runner.PreviewAsync(type, csv, o => o.UpdateMode = mode);
            var run = await _runner.RunAsync(preview);

            before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
            preview.DryRunPreview!.Warnings.ShouldContain(w => w.Contains($"different values in \"{column}\""));
            await using var db = _fixture.CreateDbContext();
            (await db.DataSyncIssues.CountAsync(i => i.RunId == run.Id && i.Code == "rows_disagree")).ShouldBe(1);
        }
    }

    private async Task ShouldChangeOnceAsync(DataSyncEntityType type, string csv)
    {
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(type, csv);
        var once = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(type, csv);

        before.DifferencesTo(once).ShouldNotBeEmpty();
        once.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }
}
