using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

[Collection("Integration Tests")]
public class ShippingImportSafetyTests : IClassFixture<ServiceTestFixture>
{
    private const string Header =
        "Shipping Option,Warehouse / Location,Country Code,State / Province Code,Rate Type,Rate,Fixed Cost,Currency,Min Delivery Days,Max Delivery Days,Next Day,Enabled\n";

    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public ShippingImportSafetyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, false)]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, true)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty, true)]
    public async Task ExportThenImport_ChangesNothing(DataSyncUpdateMode mode, bool syncRegions)
    {
        await SeedAsync();
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        void Configure(DataSyncImportOptionsDto o) => (o.UpdateMode, o.SyncWarehouseServiceRegions) = (mode, syncRegions);

        var csv = await _runner.ExportAsync(DataSyncEntityType.Shipping);
        var preview = await _runner.PreviewAsync(DataSyncEntityType.Shipping, csv, Configure);
        var run = await _runner.ImportAsync(DataSyncEntityType.Shipping, csv, Configure);

        preview.DryRunPreview!.WillCreateCount.ShouldBe(0);
        preview.DryRunPreview.WillUpdateCount.ShouldBe(11);
        preview.DryRunPreview.Warnings.ShouldBeEmpty();
        run.ItemsCreated.ShouldBe(0);
        run.ItemsUpdated.ShouldBe(11);
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Theory]
    [InlineData(5.5)]
    [InlineData(null)]
    public async Task AnExportOfAnEarlierRelease_ChangesNothing(double? fixedCost)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "GB" }]);
        var option = builder.CreateShippingOption("Standard", warehouse);
        option.FixedCost = (decimal?)fixedCost;
        await builder.SaveChangesAsync();
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        // Earlier releases wrote an option without rates as a flat rate for the rest of the world
        var (rate, cell) = fixedCost.HasValue ? ("5.50", "5.50") : ("0.00", "");
        var csv = "Option Key,Shipping Option,Warehouse / Location,Profile,Zone,Country Code,State / Province Code,Rate Type,Rate,Fixed Cost,Currency,Rate Mode,Min Order Value,Max Order Value,Include Tax In Threshold,Min Weight (kg),Max Weight (kg),Min Quantity,Max Quantity,Min Delivery Days,Max Delivery Days,Next Day,Enabled,Provider,Service Code,Description\n" +
                  $"{option.Id:D},Standard,Main,,Rest of World,*,,flat,{rate},{cell},USD,fixed,,,,,,,,2,5,false,true,flat-rate,,\n";
        await _runner.ImportAsync(DataSyncEntityType.Shipping, csv, o => o.SyncWarehouseServiceRegions = true);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task AWorldwideWarehouse_StillShipsEverywhereAfterImportingOneRate(bool? syncRegions)
    {
        var warehouse = await WarehouseAsync("Main Warehouse");

        await _runner.ImportAsync(DataSyncEntityType.Shipping, Header + "Express,Main Warehouse,GB,,flat,7.50,,USD,1,2,false,true\n",
            o => o.SyncWarehouseServiceRegions = syncRegions ?? o.SyncWarehouseServiceRegions);

        (await ReloadAsync(warehouse)).ServiceRegions.ShouldBeEmpty();
    }

    [Fact]
    public async Task RegionsAreNotChangedByDefault_AndThePreviewNamesRatesThatWillNotBeUsed()
    {
        var warehouse = await WarehouseAsync("UK Warehouse", "GB");
        const string csv = Header +
            "Express,UK Warehouse,GB,,flat,7.50,,USD,1,2,false,true\n" +
            "Express,UK Warehouse,FR,,flat,9.50,,USD,1,2,false,true\n" +
            "Express,UK Warehouse,*,,flat,19.50,,USD,1,2,false,true\n";

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Shipping, csv);
        await _runner.ImportAsync(DataSyncEntityType.Shipping, csv);

        preview.Options.SyncWarehouseServiceRegions.ShouldBeFalse();
        var warning = preview.DryRunPreview!.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain("UK Warehouse");
        warning.ShouldContain("FR");
        warning.ShouldNotContain("GB");
        (await ReloadAsync(warehouse)).ServiceRegions.ShouldHaveSingleItem().CountryCode.ShouldBe("GB");
    }

    [Fact]
    public async Task SyncingRegions_AddsNamedCountriesButNeverTheWholeWorld()
    {
        var warehouse = await WarehouseAsync("UK Warehouse", "GB");
        const string csv = Header +
            "Express,UK Warehouse,FR,,flat,9.50,,USD,1,2,false,true\n" +
            "Express,UK Warehouse,*,,flat,19.50,,USD,1,2,false,true\n";

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Shipping, csv, o => o.SyncWarehouseServiceRegions = true);
        await _runner.ImportAsync(DataSyncEntityType.Shipping, csv, o => o.SyncWarehouseServiceRegions = true);

        preview.DryRunPreview!.Warnings.ShouldNotContain(w => w.Contains("will not be used"));
        var after = await ReloadAsync(warehouse);
        after.ServiceRegions.Select(r => r.CountryCode).ShouldBe(["GB", "FR"]);
        after.CanServeRegion("US").ShouldBeFalse();
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty)]
    public async Task MissingColumns_ChangeNothing(DataSyncUpdateMode mode)
    {
        var option = await TieredOptionAsync();

        // No columns for rate type, tiers, delivery days, fixed cost or enabled
        await _runner.ImportAsync(DataSyncEntityType.Shipping,
            "Shipping Option,Warehouse / Location,Country Code,Rate,Currency\nTiered,Main,GB,6.25,USD\n", o => o.UpdateMode = mode);

        var after = await OptionAsync(option.Id);
        after.ShippingCosts.ShouldHaveSingleItem().Cost.ShouldBe(6.25m);
        after.ShippingWeightTiersJson.ShouldBe(option.ShippingWeightTiersJson);
        after.ShippingPriceTiersJson.ShouldBe(option.ShippingPriceTiersJson);
        after.ExcludedRegionsJson.ShouldBe(option.ExcludedRegionsJson);
        (after.DaysFrom, after.DaysTo, after.IsEnabled, after.FixedCost).ShouldBe((7, 9, false, 3.5m));
    }

    [Fact]
    public async Task ABlankRate_NeverBecomesFreeShipping()
    {
        var option = await TieredOptionAsync();
        const string csv = "Shipping Option,Warehouse / Location,Country Code,Rate Type,Rate,Currency\nTiered,Main,GB,flat,,USD\nTiered,Main,FR,flat,,USD\n";

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Shipping, csv, o => o.UpdateMode = DataSyncUpdateMode.PatchNonEmpty);
        var run = await _runner.ImportAsync(DataSyncEntityType.Shipping, csv, o => o.UpdateMode = DataSyncUpdateMode.PatchNonEmpty);

        preview.DryRunPreview!.Warnings.ShouldContain(w => w.Contains("no rate") && w.Contains("3"));
        run.WarningCount.ShouldBeGreaterThan(0);
        (await OptionAsync(option.Id)).ShippingCostsJson.ShouldBe(option.ShippingCostsJson);
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, true, null)]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, false, 3.5)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty, true, 3.5)]
    public async Task ABlankFixedCost_ClearsOnlyInFullMode_AfterConfirmation(DataSyncUpdateMode mode, bool isConfirmed, double? expected)
    {
        var option = await TieredOptionAsync();
        const string csv = "Shipping Option,Warehouse / Location,Country Code,Rate,Fixed Cost,Currency\nTiered,Main,GB,4.00,,USD\n";

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Shipping, csv, o => o.UpdateMode = mode);
        await _runner.ImportAsync(DataSyncEntityType.Shipping, csv, o => o.UpdateMode = mode, clearBlankValues: isConfirmed);

        DataSyncTestRunner.ValuesToClear(preview).ShouldBe(mode == DataSyncUpdateMode.PatchNonEmpty ? "" : "Fixed Cost (1)");
        (await OptionAsync(option.Id)).FixedCost.ShouldBe((decimal?)expected);
    }

    [Fact]
    public async Task ABlankFixedCost_NeverRemovesTheOnlyPriceOfAnOption()
    {
        var builder = _fixture.CreateDataBuilder();
        var option = builder.CreateShippingOption("Standard", builder.CreateWarehouse("Main"), fixedCost: 5m);
        await builder.SaveChangesAsync();
        var csv = (await _runner.ExportAsync(DataSyncEntityType.Shipping)).Replace(",5.00,", ",,");

        await _runner.ImportAsync(DataSyncEntityType.Shipping, csv, clearBlankValues: true);

        (await OptionAsync(option.Id)).FixedCost.ShouldBe(5m);
    }

    [Fact]
    public async Task EditingOneRateOfOurExport_ChangesOnlyThatRate()
    {
        await SeedAsync();
        var csv = (await _runner.ExportAsync(DataSyncEntityType.Shipping)).Replace(",7.77,", ",8.88,");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        await _runner.ImportAsync(DataSyncEntityType.Shipping, csv);

        var differences = before.DifferencesTo(await DatabaseSnapshot.CaptureAsync(_fixture));
        differences.Count.ShouldBe(2, string.Join("\n", differences));
        differences.ShouldContain(d => d.Contains(".ShippingCostsJson:") && d.Contains("8.88"));
        differences.ShouldContain(d => d.Contains(".UpdateDate:"));
    }

    [Fact]
    public async Task RatesThatTheFileDoesNotList_AreOnlyRemovedInFullModeAfterConfirmation()
    {
        var option = await TieredOptionAsync();
        const string csv = "Shipping Option,Warehouse / Location,Country Code,State / Province Code,Rate Type,Rate,Currency\nTiered,Main,GB,,flat,4.00,USD\n";

        var full = await _runner.PreviewAsync(DataSyncEntityType.Shipping, csv);
        var patch = await _runner.PreviewAsync(DataSyncEntityType.Shipping, csv, o => o.UpdateMode = DataSyncUpdateMode.PatchNonEmpty);

        DataSyncTestRunner.Losses(full).ShouldBe("2 rate(s), 1 excluded region(s)");
        DataSyncTestRunner.Losses(patch).ShouldBeEmpty();

        // Without a region column the file cannot list the excluded region, so it stays
        var withoutRegions = await _runner.PreviewAsync(DataSyncEntityType.Shipping, csv.Replace(",State / Province Code", "").Replace("GB,,", "GB,"));
        DataSyncTestRunner.Losses(withoutRegions).ShouldBe("2 rate(s)");

        var unconfirmed = await _runner.ImportAsync(DataSyncEntityType.Shipping, csv);
        unconfirmed.StageMessage!.ShouldContain("not confirmed: 2 rate(s), 1 excluded region(s)");
        var kept = await OptionAsync(option.Id);
        (kept.ShippingCosts.Single().Cost, kept.WeightTiers.Count + kept.PriceTiers.Count + kept.QuantityTiers.Count, kept.ExcludedRegions.Count).ShouldBe((4m, 2, 1));

        var confirmed = await _runner.ImportAsync(DataSyncEntityType.Shipping, csv, clearBlankValues: true);
        confirmed.StageMessage!.ShouldContain("as confirmed: 2 rate(s), 1 excluded region(s)");
        var left = await OptionAsync(option.Id);
        (left.ShippingCosts.Single().Cost, left.WeightTiers.Count + left.PriceTiers.Count + left.QuantityTiers.Count, left.ExcludedRegions.Count).ShouldBe((4m, 0, 0));
    }

    /// <summary>
    /// Without its limit, "1 to 2 kg" would become "1 kg and more".
    /// </summary>
    [Theory]
    [InlineData("weight_tier", "Min Weight (kg)", "0/2")]
    [InlineData("weight_tier", "Max Weight (kg)", "1/")]
    [InlineData("price_tier", "Min Order Value", "0/20")]
    [InlineData("price_tier", "Max Order Value", "10/")]
    [InlineData("quantity_tier", "Min Quantity", "1/5")]
    [InlineData("quantity_tier", "Max Quantity", "3/")]
    public async Task ABlankTierLimit_IsClearedOnlyInFullModeAfterConfirmation(string rateType, string column, string expected)
    {
        foreach (var hasIds in new[] { true, false })
        {
            _fixture.ResetDatabase();
            var builder = _fixture.CreateDataBuilder();
            var option = builder.CreateShippingOption("Post", builder.CreateWarehouse("Main"));
            option.FixedCost = null;
            option.SetShippingWeightTiers([new ShippingWeightTier { CountryCode = "GB", MinWeightKg = 1m, MaxWeightKg = 2m, Surcharge = 5m }]);
            option.SetPriceTiers([new ShippingPriceTier { CountryCode = "GB", MinOrderTotal = 10m, MaxOrderTotal = 20m, Rate = 5m }]);
            option.SetQuantityTiers([new ShippingQuantityTier { CountryCode = "GB", MinQuantity = 3, MaxQuantity = 5, Rate = 5m }]);
            await builder.SaveChangesAsync();
            var csv = CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Shipping), "Rate Type", rateType, column, "");
            csv = hasIds ? csv : CsvTestEditor.WithoutColumns(csv, "Merchello Rate ID");
            var before = await DatabaseSnapshot.CaptureAsync(_fixture);

            await _runner.ImportAsync(DataSyncEntityType.Shipping, csv, o => o.UpdateMode = DataSyncUpdateMode.PatchNonEmpty, clearBlankValues: true);
            before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
            DataSyncTestRunner.Losses(await _runner.PreviewAsync(DataSyncEntityType.Shipping, csv)).ShouldBe($"1 value(s) ({column} (1))");
            await _runner.ImportAsync(DataSyncEntityType.Shipping, csv);
            before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));

            await _runner.ImportAsync(DataSyncEntityType.Shipping, csv, clearBlankValues: true);
            var after = await OptionAsync(option.Id);
            var (weight, price, quantity) = (after.WeightTiers.Single(), after.PriceTiers.Single(), after.QuantityTiers.Single());
            (rateType switch
            {
                "weight_tier" => $"{weight.MinWeightKg:0.##}/{weight.MaxWeightKg:0.##}",
                "price_tier" => $"{price.MinOrderTotal:0.##}/{price.MaxOrderTotal:0.##}",
                _ => $"{quantity.MinQuantity}/{quantity.MaxQuantity}"
            }).ShouldBe(expected);
            after.ShippingCosts.ShouldBeEmpty();
        }
    }

    [Theory]
    [InlineData("Rate Type", true)]
    [InlineData("Rate Type", false)]
    [InlineData("State / Province Code", true)]
    [InlineData("State / Province Code", false)]
    [InlineData("Option Key", true)]
    [InlineData("Option Key", false)]
    [InlineData("Warehouse / Location", true)]
    [InlineData("Warehouse / Location", false)]
    [InlineData("Merchello Rate ID", true)]
    public async Task ABlankCellThatNamesTheRate_NeverMakesAnotherRateOrOption(string column, bool hasIds)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main");
        builder.CreateWarehouse("Other");
        var option = builder.CreateShippingOption("Post", warehouse, fixedCost: 5m);
        option.SetShippingCosts([new ShippingCost { CountryCode = "US", RegionCode = "CA", Cost = 7m }, new ShippingCost { CountryCode = "US", Cost = 9m }]);
        option.SetPriceTiers([new ShippingPriceTier { CountryCode = "US", RegionCode = "NY", MinOrderTotal = 10m, MaxOrderTotal = 20m, Rate = 4m }]);
        await builder.SaveChangesAsync();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Shipping);
        csv = CsvTestEditor.Edit(hasIds ? csv : CsvTestEditor.WithoutColumns(csv, "Merchello Rate ID"), "Shipping Option", "Post", column, "");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        foreach (var mode in new[] { DataSyncUpdateMode.PatchNonEmpty, DataSyncUpdateMode.CreateAndUpdate })
        {
            await _runner.ImportAsync(DataSyncEntityType.Shipping, csv, o => o.UpdateMode = mode, clearBlankValues: true);
            before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        }
    }

    /// <summary>
    /// With its ID, a rate keeps its place in the option when the merchant edits what identified it before.
    /// </summary>
    [Fact]
    public async Task EditingTheLimitsAndPlaceOfATier_ChangesThatTier()
    {
        var option = await TieredOptionAsync();
        var tier = option.PriceTiers.Single();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Shipping);
        foreach (var (column, value) in new[] { ("Min Order Value", "50"), ("Max Order Value", "75"), ("Country Code", "IE") })
        {
            csv = CsvTestEditor.Edit(csv, "Rate Type", "price_tier", column, value);
        }

        var run = await _runner.ImportAsync(DataSyncEntityType.Shipping, csv);

        var after = (await OptionAsync(option.Id)).PriceTiers.ShouldHaveSingleItem();
        (after.Id, after.CountryCode, after.MinOrderTotal, after.MaxOrderTotal, after.Rate).ShouldBe((tier.Id, "IE", 50m, 75m, 1m));
        run.StageMessage!.ShouldNotContain("confirmed");
    }

    [Fact]
    public async Task ACopiedRow_AddsARate_AlsoWhenItStillHasTheIdOfTheOriginal()
    {
        var option = await TieredOptionAsync();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Shipping);
        var original = csv.Split("\r\n").Single(l => l.Contains(option.ShippingCosts.Single().Id.ToString("D")));

        await _runner.ImportAsync(DataSyncEntityType.Shipping, csv.TrimEnd() + "\r\n" + original.Replace(",GB,GB,", ",FR,FR,").Replace("4.00", "6.00") + "\r\n");

        (await OptionAsync(option.Id)).ShippingCosts.Select(c => (c.CountryCode, c.Cost)).ShouldBe([("GB", 4m), ("FR", 6m)]);
    }

    /// <summary>
    /// Two options with the same name and the same days, and nothing in the row that tells which one it is about.
    /// </summary>
    [Fact]
    public async Task ARowThatFitsTwoOptions_IsAnError()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main");
        builder.CreateShippingOption("Post", warehouse, fixedCost: 5m).SetShippingCosts([new ShippingCost { CountryCode = "GB", Cost = 7m }]);
        builder.CreateShippingOption("Post", warehouse, fixedCost: 5m).SetShippingCosts([new ShippingCost { CountryCode = "GB", Cost = 8m }]);
        await builder.SaveChangesAsync();
        var csv = CsvTestEditor.WithoutColumns(await _runner.ExportAsync(DataSyncEntityType.Shipping), "Merchello Rate ID");
        csv = CsvTestEditor.Edit(csv, "Shipping Option", "Post", "Option Key", "");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Shipping, csv);
        var run = await _runner.ImportAsync(DataSyncEntityType.Shipping, csv);

        preview.DryRunPreview!.Warnings.Count(w => w.Contains("no Option Key")).ShouldBe(2);
        (run.ItemsCreated, run.ErrorCount).ShouldBe((0, 2));
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    /// <summary>
    /// A file of another system has no Option Key, so it cannot say which of two equal options it is about.
    /// </summary>
    [Fact]
    public async Task ARateOfAnotherSystemThatFitsTwoOptions_ChangesNeither()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main");
        builder.CreateShippingOption("Post", warehouse, fixedCost: 5m, daysFrom: 3, daysTo: 5);
        builder.CreateShippingOption("Post", warehouse, fixedCost: 6m, daysFrom: 3, daysTo: 5);
        await builder.SaveChangesAsync();
        const string csv = "Shipping Option,Warehouse / Location,Country Code,Rate Type,Rate\nPost,Main,GB,flat,4.00\n";
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Shipping, csv);
        var run = await _runner.ImportAsync(DataSyncEntityType.Shipping, csv);

        preview.DryRunPreview!.Warnings.ShouldContain(w => w.Contains("Several shipping options"));
        (preview.DryRunPreview.WillSkipCount, run.ItemsSkipped, run.ErrorCount).ShouldBe((1, 1, 1));
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task ALocationThatTwoWarehousesHave_IsAnError_UntilItIsMatched()
    {
        await WarehouseAsync("Main");
        var second = await WarehouseAsync("Main");
        var third = await WarehouseAsync("Third");
        const string csv = "Shipping Option,Warehouse / Location,Country Code,Rate Type,Rate\nPost,Main,GB,flat,4.00\n";
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Shipping, csv, o => o.DefaultWarehouseId = third.Id);
        (await _runner.ImportAsync(DataSyncEntityType.Shipping, csv, o => o.DefaultWarehouseId = third.Id)).ErrorCount.ShouldBe(1);

        preview.DryRunPreview!.Warnings.ShouldContain(w => w.Contains("several warehouses are named 'Main'"));
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));

        await _runner.ImportAsync(DataSyncEntityType.Shipping, csv, o => o.LocationWarehouseMap["Main"] = second.Id);
        await using var db = _fixture.CreateDbContext();
        (await db.ShippingOptions.AsNoTracking().SingleAsync()).WarehouseId.ShouldBe(second.Id);
    }

    [Fact]
    public async Task AnUnknownLocation_IsAnError_WhenThereAreSeveralWarehousesAndNoneWasChosen()
    {
        await WarehouseAsync("North");
        var south = await WarehouseAsync("South");
        const string csv = "Shipping Option,Warehouse / Location,Country Code,Rate Type,Rate\nPost,Leeds,GB,flat,4.00\n";

        (await _runner.ImportAsync(DataSyncEntityType.Shipping, csv)).ErrorCount.ShouldBe(1);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.ShippingOptions.CountAsync()).ShouldBe(0);
        }

        await _runner.ImportAsync(DataSyncEntityType.Shipping, csv, o => o.DefaultWarehouseId = south.Id);
        await using var after = _fixture.CreateDbContext();
        (await after.ShippingOptions.AsNoTracking().SingleAsync()).WarehouseId.ShouldBe(south.Id);
    }

    private async Task<Warehouse> WarehouseAsync(string name, params string[] countries)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse(name);
        warehouse.SetServiceRegions([.. countries.Select(c => new WarehouseServiceRegion { CountryCode = c })]);
        await builder.SaveChangesAsync();
        return warehouse;
    }

    private async Task<Warehouse> ReloadAsync(Warehouse warehouse)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Warehouses.AsNoTracking().SingleAsync(w => w.Id == warehouse.Id);
    }

    private async Task<ShippingOption> OptionAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ShippingOptions.AsNoTracking().SingleAsync(o => o.Id == id);
    }

    private async Task<ShippingOption> TieredOptionAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main");
        warehouse.SetServiceRegions([]);
        var option = builder.CreateShippingOption("Tiered", warehouse, fixedCost: 3.5m, daysFrom: 7, daysTo: 9);
        option.IsEnabled = false;
        option.SetShippingCosts([new ShippingCost { CountryCode = "GB", Cost = 4m }]);
        option.SetShippingWeightTiers([new ShippingWeightTier { CountryCode = "GB", MinWeightKg = 1m, MaxWeightKg = 2m, Surcharge = 1m }]);
        option.SetPriceTiers([new ShippingPriceTier { CountryCode = "GB", MinOrderTotal = 100m, Rate = 1m }]);
        option.SetExcludedRegions([new ShippingOptionExcludedRegion { CountryCode = "GB", RegionCode = "JE" }]);
        await builder.SaveChangesAsync();
        return option;
    }

    internal async Task SeedAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var uk = builder.CreateWarehouse("Main, \"UK\"");
        uk.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "GB" }, new WarehouseServiceRegion { CountryCode = "GB", RegionCode = "JE", IsExcluded = true }]);
        var twin = builder.CreateWarehouse("Main, \"UK\"");
        twin.SetServiceRegions([]);
        var world = builder.CreateWarehouse("World");
        world.SetServiceRegions([]);

        builder.CreateShippingOption("'Fast', \"safe\"\nand cheap", uk, fixedCost: 5m);
        builder.CreateShippingOption("Standard", twin, fixedCost: 6m);
        builder.CreateShippingOption("Standard", world, fixedCost: 7m);
        builder.CreateShippingOption("Standard", world, fixedCost: 8m);

        var unpriced = builder.CreateShippingOption("=Unpriced", world);
        unpriced.FixedCost = null;

        var flat = builder.CreateShippingOption("Flat", world, daysFrom: 0, daysTo: 0, isNextDay: true);
        flat.FixedCost = null;
        flat.IsEnabled = false;
        flat.NextDayCutOffTime = new TimeSpan(14, 30, 0);
        flat.SetShippingCosts(
        [
            new ShippingCost { CountryCode = "us", RegionCode = "ca", Cost = 7.77m },
            new ShippingCost { CountryCode = "GB", Cost = 4.125m },
            new ShippingCost { CountryCode = "*", Cost = 0m }
        ]);
        flat.SetPostcodeRules([new ShippingPostcodeRule { CountryCode = "GB", Pattern = "HS", MatchType = PostcodeMatchType.Prefix, Action = PostcodeRuleAction.Surcharge, Surcharge = 12m }]);

        var price = builder.CreateShippingOption("Price", world);
        price.FixedCost = null;
        price.SetPriceTiers(
        [
            new ShippingPriceTier { CountryCode = "GB", MinOrderTotal = 0m, MaxOrderTotal = 99.995m, Rate = 12.3456m, RateMode = ShippingPriceTierRateMode.PercentageOfSubtotal, IncludeTaxInThreshold = true },
            new ShippingPriceTier { CountryCode = "GB", MinOrderTotal = 99.995m, Rate = 1234.5m }
        ]);

        // Weight surcharges without a base cost, and more decimals than the export of earlier releases had
        var weight = builder.CreateShippingOption("Weight", world);
        weight.FixedCost = null;
        weight.SetShippingWeightTiers(
        [
            new ShippingWeightTier { CountryCode = "GB", MinWeightKg = 0m, MaxWeightKg = 0.12345m, Surcharge = 1.5m },
            new ShippingWeightTier { CountryCode = "GB", MinWeightKg = 0.12345m, Surcharge = 2.5m }
        ]);

        var quantity = builder.CreateShippingOption("Quantity", world);
        quantity.SetQuantityTiers([new ShippingQuantityTier { CountryCode = "GB", MinQuantity = 1, MaxQuantity = 1000, Rate = 0.5m, RateMode = ShippingQuantityTierRateMode.FixedPerItem }]);

        var excluded = builder.CreateShippingOption("Excluded", world, fixedCost: 9m);
        excluded.SetExcludedRegions([new ShippingOptionExcludedRegion { CountryCode = "GB", RegionCode = "GY" }]);

        var carrier = builder.CreateShippingOption("Carrier", world);
        carrier.FixedCost = null;
        carrier.ProviderKey = "ups";
        carrier.ServiceType = "03";
        await builder.SaveChangesAsync();
    }
}
