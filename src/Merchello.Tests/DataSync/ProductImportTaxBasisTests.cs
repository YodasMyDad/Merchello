using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// The prices in a file can include tax or not, and so can the prices of the shop. All cases use 20 % tax: a product costs
/// 100.00 without tax and 120.00 with tax, and its regular price is 120.00 without tax and 144.00 with tax.
/// </summary>
[Collection("Integration Tests")]
public class ProductImportTaxBasisTests : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;
    private TaxGroup _taxGroup = null!;

    public ProductImportTaxBasisTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    public async Task InitializeAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        builder.CreateWarehouse("Main");
        _taxGroup = builder.CreateTaxGroup("Standard", 20m);
        await builder.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await SetStoreAsync(pricesIncludeTax: false);

    [Theory]
    [InlineData(DataSyncTaxPriceMode.GrossIncludingTax, false)]
    [InlineData(DataSyncTaxPriceMode.GrossIncludingTax, true)]
    [InlineData(DataSyncTaxPriceMode.NetExcludingTax, false)]
    [InlineData(DataSyncTaxPriceMode.NetExcludingTax, true)]
    public async Task NewAndExistingProducts_GetThePriceThatTheShopUses(DataSyncTaxPriceMode file, bool shopIncludesTax)
    {
        await SetStoreAsync(shopIncludesTax);
        await SeedAsync("OLD");
        var (sale, regular) = file == DataSyncTaxPriceMode.GrossIncludingTax ? ("120.00", "144.00") : ("100.00", "120.00");
        var csv =
            "Handle,Title,Variant SKU,Variant Price,Variant Compare At Price,Variant Taxable\n" +
            $"old,Old,OLD,{sale},{regular},true\n" +
            $"new,New,NEW,{sale},{regular},true\n";

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Products, csv, Options(file));
        await _runner.RunAsync(preview);

        var expected = shopIncludesTax ? (120m, (decimal?)144m, true) : (100m, 120m, true);
        (await PriceAsync("OLD")).ShouldBe(expected);
        (await PriceAsync("NEW")).ShouldBe(expected);
        preview.DryRunPreview!.SamplePricePreviews.Select(p => p.StoredNetPrice).ShouldBe([expected.Item1, expected.Item1]);
        preview.DryRunPreview.StorePricesIncludeTax.ShouldBe(shopIncludesTax);

        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(DataSyncEntityType.Products, csv, Options(file));
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutAnAnswer_PricesAreStoredAsTheyAre(bool shopIncludesTax)
    {
        await SetStoreAsync(shopIncludesTax);

        await _runner.ImportAsync(DataSyncEntityType.Products,
            "Handle,Title,Variant SKU,Variant Price,Variant Compare At Price,Variant Taxable\nnew,New,NEW,120.00,144.00,true\n",
            o => o.DefaultTaxGroupId = _taxGroup.Id);

        (await PriceAsync("NEW")).ShouldBe((120m, 144m, true));
    }

    /// <summary>
    /// NET stored the prices as they are in older versions, also in a shop whose prices include tax. A saved choice keeps doing
    /// that. Only one that was made since adds the tax.
    /// </summary>
    [Theory]
    [InlineData("{\"taxPriceMode\":0}", DataSyncTaxPriceMode.AutoDetect)]
    [InlineData("{\"taxPriceMode\":1}", DataSyncTaxPriceMode.GrossIncludingTax)]
    [InlineData("{\"taxPriceMode\":0,\"orderTaxMode\":2}", DataSyncTaxPriceMode.NetExcludingTax)]
    public async Task AChoiceSavedByAnOlderVersion_KeepsItsMeaning(string optionsJson, DataSyncTaxPriceMode expected)
    {
        await SetStoreAsync(pricesIncludeTax: true);
        await SeedAsync("OLD");
        var staged = await _runner.PreviewAsync(DataSyncEntityType.Products, "Handle,Variant SKU,Variant Price\nold,OLD,120.00\n", _ => { });
        _fixture.DbContext.DataSyncMappingPresets.Add(new DataSyncMappingPreset { Name = "Supplier", EntityType = DataSyncEntityType.Products, OptionsJson = optionsJson });
        await _fixture.DbContext.SaveChangesAsync();
        await _fixture.DbContext.DataSyncSessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.OptionsJson, optionsJson));
        var service = _fixture.GetService<IDataSyncService>();

        (await service.GetMappingPresetsAsync(DataSyncEntityType.Products)).ShouldHaveSingleItem().Options!.TaxPriceMode.ShouldBe(expected);
        (await service.GetSessionAsync(staged.Id)).ShouldNotBeNull().Options.TaxPriceMode.ShouldBe(expected);
    }

    [Theory]
    [InlineData(DataSyncTaxPriceMode.GrossIncludingTax, "144.00", "120.00", false)]
    [InlineData(DataSyncTaxPriceMode.GrossIncludingTax, "144.00", "120.00", true)]
    [InlineData(DataSyncTaxPriceMode.NetExcludingTax, "120.00", "100.00", false)]
    [InlineData(DataSyncTaxPriceMode.NetExcludingTax, "120.00", "100.00", true)]
    public async Task ATimedSale_GetsThePriceThatTheShopUses(DataSyncTaxPriceMode file, string regular, string sale, bool shopIncludesTax)
    {
        await SetStoreAsync(shopIncludesTax);
        await SeedAsync("TIMED");

        await _runner.ImportAsync(DataSyncEntityType.Products,
            "Handle,Variant SKU,Variant Price,Sale Price,Sale Start (UTC),Sale End (UTC)\n" +
            $"timed,TIMED,{regular},{sale},2020-01-01T00:00:00Z,2090-01-01T00:00:00Z\n",
            Options(file));

        (await PriceAsync("TIMED")).ShouldBe(shopIncludesTax ? (120m, 144m, true) : (100m, 120m, true));
    }

    [Theory]
    [InlineData(DataSyncTaxPriceMode.GrossIncludingTax, false)]
    [InlineData(DataSyncTaxPriceMode.NetExcludingTax, true)]
    public async Task ProductsThatAreNotTaxable_KeepThePriceInTheFile(DataSyncTaxPriceMode file, bool shopIncludesTax)
    {
        await SetStoreAsync(shopIncludesTax);
        await SeedAsync("OLD");

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Products,
            "Handle,Title,Variant SKU,Variant Price,Variant Taxable\nold,Old,OLD,100.00,false\nbook,Book,BOOK,100.00,false\n",
            o =>
            {
                Options(file)(o);
                o.SourceTaxRatePercent = 20m;
            });
        await _runner.RunAsync(preview);

        (await PriceAsync("OLD")).ShouldBe((100m, null, false));
        (await PriceAsync("BOOK")).ShouldBe((100m, null, false));
        preview.DryRunPreview!.SamplePricePreviews.Select(p => (p.StoredNetPrice, p.TaxRatePercent)).ShouldBe([(100m, 0m), (100m, 0m)]);
    }

    private Action<DataSyncImportOptionsDto> Options(DataSyncTaxPriceMode mode) =>
        o => (o.TaxPriceMode, o.DefaultTaxGroupId) = (mode, _taxGroup.Id);

    private async Task SetStoreAsync(bool pricesIncludeTax) =>
        (await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello.PricesIncludeTax = pricesIncludeTax;

    private async Task SeedAsync(string sku)
    {
        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot($"Widget {sku}", _taxGroup);
        root.RootUrl = sku.ToLowerInvariant();
        builder.CreateProduct($"Widget {sku}", root, 10m).Sku = sku;
        await builder.SaveChangesAsync();
    }

    private async Task<(decimal Price, decimal? PreviousPrice, bool OnSale)> PriceAsync(string sku)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Products.AsNoTracking()
            .Where(p => p.Sku == sku)
            .Select(p => new ValueTuple<decimal, decimal?, bool>(p.Price, p.PreviousPrice, p.OnSale))
            .SingleAsync();
    }
}
