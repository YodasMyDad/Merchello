using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

[Collection("Integration Tests")]
public class DataSyncNumberPreviewTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public DataSyncNumberPreviewTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData("1,250", DataSyncIssueSeverity.Warning, "read as 1250")]
    [InlineData("1.250", DataSyncIssueSeverity.Warning, "read as 1.25")]
    public async Task Preview_SaysHowAnAmbiguousNumberIsRead(string price, DataSyncIssueSeverity severity, string message)
    {
        var session = await _runner.PreviewAsync(DataSyncEntityType.Products,
            $"Handle,Title,Variant SKU,Variant Price\na,A,A-1,\"{price}\"\n");

        var issue = session.Validation!.Issues.Single(i => i.Code == "ambiguous_number");
        issue.Severity.ShouldBe(severity);
        issue.Message.ShouldContain(message);
        session.Validation.IsValid.ShouldBeTrue();
    }

    [Fact]
    public async Task Preview_DoesNotWarnAboutADotNextToPlainDecimals()
    {
        var session = await _runner.PreviewAsync(DataSyncEntityType.Products,
            "Handle,Title,Variant SKU,Variant Price\na,A,A-1,1.250\nb,B,B-1,12.50\n");

        session.Validation!.Issues.Single(i => i.Code == "ambiguous_number").Severity.ShouldBe(DataSyncIssueSeverity.Info);
    }

    [Theory]
    [InlineData("Products", "Handle,Title,Variant SKU,Variant Price\na,A,A-1,12.5O\n")]
    [InlineData("Products", "Handle,Title,Variant SKU,Variant Inventory Qty\na,A,A-1,five\n")]
    [InlineData("Products", "Handle,Title,Variant SKU,Variant Inventory Qty\na,A,A-1,5.5\n")]
    [InlineData("Inventory", "Handle,SKU,Location,Available\na,A-1,Main,lots\n")]
    [InlineData("Shipping", "Shipping Option,Warehouse / Location,Country Code,Rate\nStandard,Main,GB,cheap\n")]
    public async Task ANumberThatCannotBeRead_IsARowErrorAndBlocksTheImport(string entity, string csv)
    {
        var entityType = Enum.Parse<DataSyncEntityType>(entity);
        var builder = _fixture.CreateDataBuilder();
        builder.CreateWarehouse("Main");
        await builder.SaveChangesAsync();

        var session = await _runner.PreviewAsync(entityType, csv);

        var error = session.Validation!.Issues.Single(i => i.Severity == DataSyncIssueSeverity.Error);
        error.RowNumber.ShouldBe(2);
        (await _fixture.GetService<IDataSyncService>().CommitSessionAsync(session.Id, "user", "User")).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ShopifyNotStockedMarker_IsNotAnError()
    {
        var session = await _runner.PreviewAsync(DataSyncEntityType.Inventory,
            "Handle,SKU,Location,Available (not editable),On hand (current)\na,A-1,Main,not stocked,not stocked\n");

        session.Validation!.IsValid.ShouldBeTrue();
    }
}
