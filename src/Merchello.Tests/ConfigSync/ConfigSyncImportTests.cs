using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Markets.Models;
using Merchello.Core.Mcp.Tools.Read;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.ConfigSync;

/// <summary>Imports a config file into a store that already has data, as uSync, Deploy and the Backoffice do.</summary>
[Collection("Integration Tests")]
public class ConfigSyncImportTests : IClassFixture<ServiceTestFixture>
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloStore _store = new MerchelloStoreFactory().CreateStore("default", "Shop", "EUR", "DE", isDefault: true);
    private readonly TaxGroup _taxGroup = new() { Name = "Standard", TaxPercentage = 20m };
    private readonly Market _market = new() { Name = "Europe", Alias = "eu", CurrencyCode = "EUR" };

    public ConfigSyncImportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        var db = _fixture.DbContext;
        db.MerchelloStores.Add(_store);
        db.TaxGroups.Add(_taxGroup);
        db.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = _taxGroup.Id, CountryCode = "FR", TaxPercentage = 20m });
        db.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = _taxGroup.Id, CountryCode = "CA", RegionCode = "ON", TaxPercentage = 13m });
        _market.StoreId = _store.Id;
        db.Markets.Add(_market);
        db.MarketCountries.Add(new MarketCountry { MarketId = _market.Id, CountryCode = "FR" });
        db.MarketCountries.Add(new MarketCountry { MarketId = _market.Id, CountryCode = "ES" });
        db.CustomOrderStatuses.Add(new CustomOrderStatus { StoreId = _store.Id, Alias = "packing", Name = "Packing" });
        db.ReturnReasons.Add(new ReturnReason { StoreId = _store.Id, Name = "Too small" });
        db.DocumentTemplates.Add(new DocumentTemplate { StoreId = _store.Id, Alias = "invoice", Name = "Invoice", IsDefault = true });
        db.EmailConfigurations.Add(new EmailConfiguration
        {
            StoreId = _store.Id, Name = "Order", Topic = "order.created", TemplatePath = "OrderConfirmation.cshtml", ToExpression = "a", SubjectExpression = "b"
        });
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Import_AddsChangesAndRemovesRegionalRatesOfAnExistingTaxGroup()
    {
        var file = await ExportAsync();
        var rates = file["taxGroups"]![0]!["rates"]!.AsArray();
        rates.RemoveAt(0);
        rates[0]!["taxPercentage"] = 21m;
        rates.Add(new JsonObject { ["id"] = Guid.NewGuid(), ["countryCode"] = "de", ["taxPercentage"] = 19m });
        rates.Add(new JsonObject { ["countryCode"] = "US", ["regionCode"] = " ca ", ["taxPercentage"] = 7.25m });

        await ShouldImportAsync(file);

        await using var db = _fixture.CreateDbContext();
        (await db.TaxGroupRates.AsNoTracking().ToListAsync())
            .Select(r => $"{r.CountryCode}/{r.RegionCode} {r.TaxPercentage.ToString("0.##", CultureInfo.InvariantCulture)}")
            .Order(StringComparer.Ordinal)
            .ShouldBe(["DE/ 19", "FR/ 21", "US/CA 7.25"]);
    }

    [Fact]
    public async Task Import_ChangesTheCountriesOfAnExistingMarket()
    {
        var file = await ExportAsync();
        file["markets"]![0]!["countryCodes"] = new JsonArray("FR", "DE", "it", "IT");

        await ShouldImportAsync(file);

        (await GetCountriesAsync()).ShouldBe(["DE", "FR", "IT"]);
    }

    [Fact]
    public async Task Import_ListThatIsNotInTheFile_LeavesTheTargetAlone_AndAnEmptyListClearsIt()
    {
        var file = await ExportAsync();
        file["taxGroups"]![0]!["taxPercentage"] = 25m;
        file["taxGroups"]![0]!.AsObject().Remove("rates");
        file["markets"]![0]!["name"] = "Euroland";
        file["markets"]![0]!.AsObject().Remove("countryCodes");
        file.Remove("storeSettings");
        await ShouldImportAsync(file);

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.TaxGroupRates.CountAsync()).ShouldBe(2);
            (await db.MerchelloStores.SingleAsync()).StoreCurrencyCode.ShouldBe("EUR");
        }

        (await GetCountriesAsync()).ShouldBe(["ES", "FR"]);

        file["taxGroups"]![0]!["rates"] = new JsonArray();
        file["markets"]![0]!["countryCodes"] = new JsonArray();
        await ShouldImportAsync(file);

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.TaxGroupRates.CountAsync()).ShouldBe(0);
        }

        (await GetCountriesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Import_ThatRunsTwice_ChangesNothingTheSecondTime()
    {
        var file = await ExportAsync();
        // Everything that the import cleans up, and that the next one could take for a new difference.
        file["storeSettings"]!["invoiceNumberPrefix"] = "";
        file["storeSettings"]!["lowStockThreshold"] = -3;
        file["storeSettings"]!["reviews"]!["maxPhotosPerReview"] = 99;
        file["taxGroups"]![0]!["taxPercentage"] = 19.255m;
        file["markets"]![0]!["id"] = Guid.NewGuid();
        file["markets"]![0]!["alias"] = "EU";
        file["customOrderStatuses"]![0]!["colorHex"] = "ff0000";
        file["customOrderStatuses"]!.AsArray().Add(new JsonObject { ["alias"] = "On-Hold", ["name"] = " On hold " });
        file["returnReasons"]![0]!["description"] = " ";
        file["documentTemplates"]!.AsArray().Add(new JsonObject { ["alias"] = "Second", ["name"] = "Second", ["isDefault"] = true });
        file["emailTemplates"]![0]!["id"] = Guid.Empty;
        file["emailTemplates"]![0]!["subjectExpression"] = "New";

        (await ShouldImportAsync(file)).UpdateCount.ShouldBeGreaterThan(0);
        var hash = await GetHashAsync();
        var second = await ShouldImportAsync(file);

        second.Items.Where(i => i.ChangeType != "Unchanged").Select(i => $"{i.EntityType}: {i.Summary}").ShouldBeEmpty();
        (await GetHashAsync()).ShouldBe(hash);
    }

    [Fact]
    public async Task Import_WithOneError_ChangesNothingAtAll()
    {
        var file = await ExportAsync();
        file["storeSettings"]!["displayName"] = "Changed";
        file["taxGroups"]![0]!["rates"]!.AsArray().Add(new JsonObject { ["countryCode"] = "DE", ["taxPercentage"] = 19m });
        file["returnReasons"]![0]!["name"] = new string('x', 201);

        var result = await ImportAsync(file, dryRun: false);

        result.Success.ShouldBeFalse();
        await using var db = _fixture.CreateDbContext();
        (await db.MerchelloStores.SingleAsync()).DisplayName.ShouldBe("Shop");
        (await db.TaxGroupRates.CountAsync()).ShouldBe(2);
    }

    [Theory]
    [InlineData("a text that is too long for the column", "Return reason")]
    [InlineData("an unknown rounding rule", "rounding rule 'Dot49'")]
    [InlineData("an unknown tax calculation source", "tax calculation source 'Moon'")]
    [InlineData("an unknown order status", "mapped order status 'Lost'")]
    [InlineData("an invalid country", "country code 'Germany'")]
    [InlineData("a regional rate twice", "more than one regional rate for 'FR'")]
    [InlineData("an alias twice", "in the file more than once")]
    [InlineData("a market without an alias", "has no alias")]
    [InlineData("an adjustment that is too large", "is too large")]
    [InlineData("a name of another market", "Rename or delete that one first")]
    [InlineData("a null in a list", "empty item")]
    [InlineData("an unknown shipping tax mode", "shipping tax mode 'Maybe'")]
    public async Task Preview_AndImport_GiveTheSameErrorOnEveryDatabase(string problem, string expected)
    {
        await using (var db = _fixture.CreateDbContext())
        {
            db.Markets.Add(new Market { StoreId = _store.Id, Name = "World", Alias = "world", SortOrder = 5 });
            await db.SaveChangesAsync();
        }

        var file = await ExportAsync();
        var market = file["markets"]![0]!;
        switch (problem)
        {
            case "a text that is too long for the column": file["returnReasons"]![0]!["description"] = new string('x', 1001); break;
            case "an unknown rounding rule": market["roundingRule"] = "Dot49"; break;
            case "an unknown tax calculation source": file["storeSettings"]!["taxCalculationSource"] = "Moon"; break;
            case "an unknown order status": file["customOrderStatuses"]![0]!["mappedOrderStatus"] = "Lost"; break;
            case "an invalid country": market["countryCodes"] = new JsonArray("Germany"); break;
            case "a regional rate twice": file["taxGroups"]![0]!["rates"]!.AsArray().Add(new JsonObject { ["countryCode"] = "fr", ["taxPercentage"] = 1m }); break;
            case "an alias twice": file["markets"]!.AsArray().Add(new JsonObject { ["alias"] = "EU", ["name"] = "Again" }); break;
            case "a market without an alias": market["alias"] = " "; break;
            case "an adjustment that is too large": market["priceAdjustmentPercent"] = 123456789012345m; break;
            case "a name of another market":
                market["alias"] = "world";
                file["markets"]!.AsArray().RemoveAt(1);
                break;
            case "a null in a list": file["markets"]!.AsArray().Add(null); break;
            case "an unknown shipping tax mode": market["shippingTaxMode"] = "Maybe"; break;
        }

        // A second mistake, to see that a preview does not stop at the first one.
        file["storeSettings"]!["storeCurrencyCode"] = "EURO";

        var preview = await ImportAsync(file, dryRun: true);
        var import = await ImportAsync(file, dryRun: false);

        preview.Success.ShouldBeFalse();
        import.Success.ShouldBeFalse();
        var messages = preview.Messages.Select(m => m.Message!).ToList();
        messages.ShouldContain(m => m.Contains(expected));
        messages.ShouldContain(m => m.Contains("currency code must be a valid"));
        import.Messages.Select(m => m.Message!).ShouldBe(messages);
        using var scope = _fixture.CreateScope();
        (await CreateService(scope).PreviewDiffAsync(new ConfigSyncImportRequestDto { Snapshot = Read(file) })).Errors.ShouldBe(messages);
    }

    [Fact]
    public async Task Preview_ReportsWhatTheImportDoes_AndChangesNothing()
    {
        var file = await ExportAsync();
        file["storeSettings"]!["checkout"]!["primaryColor"] = "#123456";
        file["taxGroups"]![0]!["rates"]!.AsArray().Add(new JsonObject { ["countryCode"] = "DE", ["taxPercentage"] = 19m });
        file["markets"]![0]!["isDefault"] = true;
        file["markets"]!.AsArray().Add(new JsonObject { ["alias"] = "uk", ["name"] = "UK", ["currencyCode"] = "GBP", ["countryCodes"] = new JsonArray("GB") });
        var before = await GetHashAsync();

        var preview = (await ImportAsync(file, dryRun: true)).ResultObject!;
        (await GetHashAsync()).ShouldBe(before);
        var import = await ShouldImportAsync(file);

        JsonSerializer.Serialize(preview.Items).ShouldBe(JsonSerializer.Serialize(import.Items));
        preview.Items.Single(i => i.EntityType == "StoreSettings").Summary.ShouldBe("checkout.primaryColor: #000000 → #123456");
        preview.Items.Single(i => i.EntityType == "TaxGroup").Summary.ShouldBe("rates: (none) → DE 19");
        preview.Items.Single(i => i.DisplayName == "UK").ChangeType.ShouldBe("Create");
    }

    [Fact]
    public async Task McpPreview_ListsTheErrors_AndSkipsWhatItIsToldToSkip()
    {
        var file = await ExportAsync();
        file["markets"]![0]!["roundingRule"] = "Dot49";
        file["returnReasons"]![0]!["name"] = "";
        using var scope = _fixture.CreateScope();
        var tool = new PreviewStoreConfigDiffMcpTool(CreateService(scope));

        async Task<List<string>> GetErrorsAsync(bool includeReturnReasons) => ((ConfigSyncDiffResultDto)(await tool.ExecuteAsync(
            null!,
            JsonSerializer.SerializeToElement(new { snapshot = file, includeReturnReasons }))).Data!).Errors;

        (await GetErrorsAsync(includeReturnReasons: true)).Count.ShouldBe(2);
        (await GetErrorsAsync(includeReturnReasons: false)).Single().ShouldContain("Dot49");
    }

    [Fact]
    public async Task Import_ItemWithTheIdOfOneRowAndTheNameOfAnother_ChangesTheRowWithTheId()
    {
        await using (var db = _fixture.CreateDbContext())
        {
            db.EmailConfigurations.Add(new EmailConfiguration { StoreId = _store.Id, Name = "Order", Topic = "order.created", SubjectExpression = "second" });
            await db.SaveChangesAsync();
        }

        var file = await ExportAsync();
        var emails = file["emailTemplates"]!.AsArray();
        emails.Select(e => (string)e!["name"]!).ShouldBe(["Order", "Order"]);
        var last = emails[1]!.DeepClone();
        last["enabled"] = false;
        emails.RemoveAt(1);
        emails.Insert(0, last);

        await ShouldImportAsync(file);

        await using var check = _fixture.CreateDbContext();
        (await check.EmailConfigurations.SingleAsync(e => !e.Enabled)).Id.ShouldBe((Guid)last["id"]!);
        (await check.EmailConfigurations.CountAsync()).ShouldBe(2);
    }

    [Theory]
    [InlineData("sv-SE")]
    [InlineData("tr-TR")]
    [InlineData("cs-CZ")]
    public async Task Export_OrdersEverythingTheSameInEveryCulture(string culture)
    {
        await using (var db = _fixture.CreateDbContext())
        {
            // Cultures and database collations sort these differently: case, accents, "ch" and "i".
            foreach (var name in new[] { "b", "A", "a1", "Z", "ä", "ch", "cz", "I", "i2", "_" })
            {
                db.TaxGroups.Add(new TaxGroup { Name = name });
                db.ReturnReasons.Add(new ReturnReason { StoreId = _store.Id, Name = name });
                db.EmailConfigurations.Add(new EmailConfiguration { StoreId = _store.Id, Name = name, Topic = name });
            }

            await db.SaveChangesAsync();
        }

        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            var file = await ExportAsync();

            foreach (var (list, field) in new[] { ("taxGroups", "name"), ("returnReasons", "name"), ("emailTemplates", "topic") })
            {
                var names = file[list]!.AsArray().Select(x => (string)x![field]!).ToList();
                names.ShouldBe(names.Order(StringComparer.Ordinal).ToList(), $"the order of {list}");
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private async Task<List<string>> GetCountriesAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.MarketCountries.Where(c => c.MarketId == _market.Id).Select(c => c.CountryCode).ToListAsync())
            .Order(StringComparer.Ordinal).ToList();
    }

    private async Task<JsonObject> ExportAsync()
    {
        using var scope = _fixture.CreateScope();
        return JsonSerializer.SerializeToNode(await CreateService(scope).ExportAsync(), Json)!.AsObject();
    }

    private async Task<string> GetHashAsync() =>
        ConfigSyncContentHash.Compute(JsonSerializer.SerializeToElement(await ExportAsync()));

    private async Task<ConfigSyncDiffResultDto> ShouldImportAsync(JsonObject file)
    {
        var result = await ImportAsync(file, dryRun: false);
        result.Success.ShouldBeTrue(string.Join(" ", result.Messages.Select(m => m.Message)));
        return result.ResultObject!;
    }

    private async Task<Core.Shared.Models.CrudResult<ConfigSyncDiffResultDto>> ImportAsync(JsonObject file, bool dryRun)
    {
        using var scope = _fixture.CreateScope();
        return await CreateService(scope).ImportAsync(new ConfigSyncImportRequestDto { Snapshot = Read(file), DryRun = dryRun });
    }

    private static StoreConfigSnapshotDto Read(JsonObject file) => file.Deserialize<StoreConfigSnapshotDto>(Json)!;

    private static IStoreConfigSyncService CreateService(IServiceScope scope) =>
        ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider);
}
