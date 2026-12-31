using System.Text.Json.Nodes;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Blank cells only clear values that a person has seen in the preview and confirmed.
/// </summary>
[Collection("Integration Tests")]
public class BlankValueConfirmationTests : IClassFixture<ServiceTestFixture>
{
    private const string Csv = "Handle,Title,Vendor,SEO Title,Variant SKU,Variant Price\nblank,Widget,,,BLANK,12\n";

    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public BlankValueConfirmationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Fact]
    public async Task WithoutConfirmation_TheRestIsImported_AndTheResultSaysHowManyValuesWereLeft()
    {
        await SeedAsync();

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, Csv);

        (await ProductAsync()).ShouldBe(("Acme", "Seo", 12m));
        run.Status.ShouldBe(DataSyncRunStatus.Completed);
        run.StageMessage!.ShouldContain("2 value(s)");
        run.Summary!.VerificationMessage!.ShouldContain("2 value(s)");
        await using var db = _fixture.CreateDbContext();
        var issue = await db.DataSyncIssues.AsNoTracking().SingleAsync(i => i.RunId == run.Id);
        (issue.Code, issue.Severity).ShouldBe(("blank_values_left", DataSyncIssueSeverity.Info));
        issue.Message.ShouldContain("SEO Title (1), Vendor (1)");
    }

    [Fact]
    public async Task WithConfirmation_TheResultAndTheHistorySayWhatWasCleared()
    {
        await SeedAsync();

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, Csv, clearBlankValues: true);

        (await ProductAsync()).ShouldBe((null, null, 12m));
        const string cleared = "2 value(s) (SEO Title (1), Vendor (1))";
        run.StageMessage!.ShouldContain(cleared);
        run.Summary!.VerificationMessage!.ShouldContain(cleared);
        await using var db = _fixture.CreateDbContext();
        var issue = await db.DataSyncIssues.AsNoTracking().SingleAsync(i => i.RunId == run.Id);
        (issue.Code, issue.Severity).ShouldBe(("values_cleared", DataSyncIssueSeverity.Info));
        issue.Message.ShouldContain(cleared);
        issue.Message.ShouldContain("Revert cannot restore them");
    }

    [Fact]
    public async Task AConfirmationWithoutTheFingerprintOfThePreview_IsRefused()
    {
        await SeedAsync();
        var session = await _runner.PreviewAsync(DataSyncEntityType.Products, Csv);

        var refused = await _fixture.GetService<IDataSyncService>().CommitSessionAsync(
            new CommitDataSyncSessionParameters { SessionId = session.Id, ClearBlankValues = true });

        refused.Success.ShouldBeFalse();
        refused.Messages.ShouldHaveSingleItem().Message!.ShouldContain("\"clearFingerprint\"");
        (await ProductAsync()).ShouldBe(("Acme", "Seo", 10m));
    }

    [Fact]
    public async Task AValueThatChangesWhileTheImportWaits_IsLeft_AndTheResultSaysSo()
    {
        await SeedAsync();
        var session = await _runner.PreviewAsync(DataSyncEntityType.Products, Csv);
        var run = (await CommitAsync(session)).ResultObject!;
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.RootProducts.SingleAsync()).Vendor = "Bravo";
            await db.SaveChangesAsync();
        }

        await _fixture.GetService<IDataSyncService>().TryProcessNextQueuedRunAsync();

        (await ProductAsync()).ShouldBe(("Bravo", null, 12m));
        var message = (await _fixture.GetService<IDataSyncService>().GetRunAsync(run.Id))!.Summary!.VerificationMessage!;
        message.ShouldContain("Cleared or removed as confirmed: 1 value(s) (SEO Title (1))");
        message.ShouldContain("not confirmed: 1 value(s) (Vendor (1))");
    }

    /// <summary>
    /// The page still shows one value when a colleague or the assistant blanks more cells of the same session.
    /// </summary>
    [Fact]
    public async Task ATickForOneValue_DoesNotConfirmValuesThatSomeoneElseAddedToTheSession()
    {
        await SeedProductsAsync(("a", "Acme"), ("b", "Acme"));
        var seen = await _runner.PreviewAsync(DataSyncEntityType.Products, "Handle,Vendor,SEO Title,Variant SKU,Variant Price\na,,Seo,A,10\nb,Acme,Seo,B,10\n");
        DataSyncTestRunner.ValuesToClear(seen).ShouldBe("Vendor (1)");
        (await _fixture.GetService<IDataSyncService>().PatchSessionCellsAsync(seen.Id, new PatchDataSyncCellsDto
        {
            Overrides =
            [
                new DataSyncCellOverrideDto { RowNumber = 3, ColumnName = "SEO Title", Value = "" },
                new DataSyncCellOverrideDto { RowNumber = 3, ColumnName = "Vendor", Value = "" }
            ]
        })).Success.ShouldBeTrue();

        var refused = await _runner.ConfirmAsync(seen);

        refused.Success.ShouldBeFalse();
        refused.Messages.ShouldHaveSingleItem().Message!.ShouldContain("3 value(s) (Vendor (2), SEO Title (1))");
        (await VendorsAsync()).ShouldBe(["a: Acme", "b: Acme"]);
    }

    /// <summary>
    /// The number of values is the same, so only the list itself shows the difference.
    /// </summary>
    [Fact]
    public async Task ATickForOneProduct_DoesNotClearAnotherOne()
    {
        await SeedProductsAsync(("a", "Acme"), ("b", null));
        var seen = await _runner.PreviewAsync(DataSyncEntityType.Products, "Handle,Vendor,Variant SKU\na,,A\nb,,B\n");
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.RootProducts.SingleAsync(r => r.RootUrl == "a")).Vendor = null;
            (await db.RootProducts.SingleAsync(r => r.RootUrl == "b")).Vendor = "Bravo";
            await db.SaveChangesAsync();
        }

        (await _runner.ConfirmAsync(seen)).Success.ShouldBeFalse();

        (await VendorsAsync()).ShouldBe(["a: ", "b: Bravo"]);
    }

    [Theory]
    [InlineData(true)] // staged by a release that did not list these values
    [InlineData(false)] // the shop was edited after the preview
    public async Task ConfirmingAPreviewThatDidNotShowTheValues_IsRefused_AndShowsThem(bool isStagedBeforeTheUpgrade)
    {
        await SeedAsync(hasVendor: isStagedBeforeTheUpgrade);
        var session = await _runner.PreviewAsync(DataSyncEntityType.Products, Csv);
        await using (var db = _fixture.CreateDbContext())
        {
            if (isStagedBeforeTheUpgrade)
            {
                var row = await db.DataSyncSessions.SingleAsync(s => s.Id == session.Id);
                var preview = JsonNode.Parse(row.DryRunPreviewJson!)!.AsObject();
                preview.Remove("valuesToClear").ShouldBeTrue();
                preview.Remove("clearFingerprint").ShouldBeTrue();
                row.DryRunPreviewJson = preview.ToJsonString();
            }
            else
            {
                (await db.RootProducts.SingleAsync()).Vendor = "Acme";
            }

            await db.SaveChangesAsync();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var refused = await _runner.ConfirmAsync((await _fixture.GetService<IDataSyncService>().GetSessionAsync(session.Id))!);
        refused.Success.ShouldBeFalse();
        refused.Messages.ShouldHaveSingleItem().Message!.ShouldContain("Vendor (1)");
        (await ProductAsync()).ShouldBe(("Acme", "Seo", 10m));
        var renewed = (await _fixture.GetService<IDataSyncService>().GetSessionAsync(session.Id))!;
        DataSyncTestRunner.ValuesToClear(renewed).ShouldBe("SEO Title (1), Vendor (1)");

        (await _runner.ConfirmAsync(renewed)).Success.ShouldBeTrue();
        (await ProductAsync()).ShouldBe((null, null, 12m));
    }

    [Fact]
    public async Task ARunQueuedBeforeTheUpgrade_ClearsNothing()
    {
        await SeedAsync();
        var session = await _runner.PreviewAsync(DataSyncEntityType.Products, Csv);
        var run = (await CommitAsync(session)).ResultObject!;
        await using (var db = _fixture.CreateDbContext())
        {
            var row = await db.DataSyncRuns.SingleAsync(r => r.Id == run.Id);
            var snapshot = JsonNode.Parse(row.OptionsJson!)!.AsObject();
            snapshot.Remove("confirmedLosses").ShouldBeTrue();
            row.OptionsJson = snapshot.ToJsonString();
            await db.SaveChangesAsync();
        }

        await _fixture.GetService<IDataSyncService>().TryProcessNextQueuedRunAsync();

        (await ProductAsync()).ShouldBe(("Acme", "Seo", 12m));
    }

    private Task<CrudResult<DataSyncRunDto>> CommitAsync(DataSyncSessionDto session) =>
        _fixture.GetService<IDataSyncService>().CommitSessionAsync(new CommitDataSyncSessionParameters
        {
            SessionId = session.Id,
            ClearBlankValues = true,
            ClearFingerprint = session.DryRunPreview!.ClearFingerprint
        });

    private async Task SeedProductsAsync(params (string Handle, string? Vendor)[] products)
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup();
        var type = builder.CreateProductType();
        foreach (var (handle, vendor) in products)
        {
            var root = builder.CreateProductRoot(handle, taxGroup, type);
            (root.RootUrl, root.Vendor, root.PageTitle) = (handle, vendor, "Seo");
            builder.CreateProduct(handle, root, 10m).Sku = handle.ToUpperInvariant();
        }

        await builder.SaveChangesAsync();
    }

    private async Task<List<string>> VendorsAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.RootProducts.AsNoTracking().OrderBy(r => r.RootUrl).Select(r => $"{r.RootUrl}: {r.Vendor}").ToListAsync();
    }

    private async Task SeedAsync(bool hasVendor = true)
    {
        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Widget");
        (root.RootUrl, root.Vendor, root.PageTitle) = ("blank", hasVendor ? "Acme" : null, "Seo");
        builder.CreateProduct("Widget", root, 10m).Sku = "BLANK";
        await builder.SaveChangesAsync();
    }

    private async Task<(string? Vendor, string? SeoTitle, decimal Price)> ProductAsync()
    {
        await using var db = _fixture.CreateDbContext();
        var product = await db.Products.AsNoTracking().Include(p => p.ProductRoot).SingleAsync();
        return (product.ProductRoot.Vendor, product.ProductRoot.PageTitle is { Length: > 0 } title ? title : null, product.Price);
    }
}
