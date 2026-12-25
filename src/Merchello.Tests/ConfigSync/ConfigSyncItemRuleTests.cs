using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Models;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Data;
using Merchello.Core.Markets.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.ConfigSync;

/// <summary>What an import refuses, and what it leaves alone or only warns about, item by item.</summary>
[Collection("Integration Tests")]
public class ConfigSyncItemRuleTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly Mock<IMerchelloNotificationPublisher> _publisher = new();
    private static readonly string[] Lists = ["taxGroups", "markets", "customOrderStatuses", "returnReasons", "documentTemplates", "emailTemplates"];

    private const string View = "~/Views/Merchello/Print/A.cshtml";

    /// <summary>Every rule of an item: a wrong value is refused, also when it is the only thing in the file beside the ID.</summary>
    [Theory]
    [InlineData("taxGroups", """{"name":" "}""", "no name")]
    [InlineData("taxGroups", """{"taxPercentage":101}""", "Invalid tax percentage")]
    [InlineData("taxGroups", """{"taxPercentage":-1}""", "Invalid tax percentage")]
    [InlineData("taxGroups", """{"rates":[{"countryCode":"FR","taxPercentage":101}]}""", "Invalid tax percentage")]
    [InlineData("taxGroups", """{"rates":[{"countryCode":"FRA","taxPercentage":1}]}""", "invalid country code")]
    [InlineData("taxGroups", """{"rates":[{"countryCode":"FR","taxPercentage":1},{"countryCode":"fr","taxPercentage":2}]}""", "more than one regional rate")]
    [InlineData("taxGroups", """{"rates":[{"countryCode":"FR"},{"countryCode":"fr"}]}""", "more than one regional rate")]
    [InlineData("taxGroups", """{"rates":[null]}""", "empty regional rate")]
    [InlineData("taxGroups", """{"rates":[{"countryCode":"FR"},null]}""", "empty regional rate")]
    [InlineData("taxGroups", """{"rates":[{"countryCode":null}]}""", "without a tax percentage")]
    [InlineData("taxGroups", """{"rates":[{"taxPercentage":3}]}""", "invalid country code")]
    [InlineData("markets", """{"name":""}""", "no name")]
    [InlineData("markets", """{"alias":""}""", "no alias")]
    [InlineData("markets", """{"currencyCode":"EURO"}""", "invalid currency code")]
    [InlineData("markets", """{"currencyCode":null}""", "invalid currency code")]
    [InlineData("markets", """{"roundingRule":"?"}""", "invalid rounding rule")]
    [InlineData("markets", """{"shippingTaxMode":"?"}""", "invalid shipping tax mode")]
    [InlineData("markets", """{"countryCodes":["FRA"]}""", "invalid country code")]
    [InlineData("customOrderStatuses", """{"name":""}""", "no name")]
    [InlineData("customOrderStatuses", """{"alias":""}""", "no alias")]
    [InlineData("customOrderStatuses", """{"mappedOrderStatus":"?"}""", "invalid mapped order status")]
    [InlineData("returnReasons", """{"name":""}""", "no name")]
    [InlineData("documentTemplates", """{"name":""}""", "no name")]
    [InlineData("documentTemplates", """{"alias":""}""", "alias")]
    [InlineData("documentTemplates", """{"alias":"a b"}""", "alias")]
    [InlineData("documentTemplates", """{"entityType":"?"}""", "EntityType")]
    [InlineData("documentTemplates", """{"templateType":"?"}""", "TemplateType")]
    [InlineData("documentTemplates", """{"outputFormat":"?"}""", "OutputFormat")]
    [InlineData("documentTemplates", """{"outputFormat":"Csv"}""", "Print templates must use")]
    [InlineData("documentTemplates", """{"templateType":"Export"}""", "Export templates must use")]
    [InlineData("documentTemplates", """{"templateType":"Export","outputFormat":"Csv"}""", "Unknown CSV")]
    [InlineData("documentTemplates", """{"viewPath":"/etc/passwd"}""", "TemplatePath must be")]
    [InlineData("documentTemplates", """{"templateContent":"LONG1000000"}""", "Template content must be")]
    [InlineData("documentTemplates", """{"pdfSettings":{"paperSize":99}}""", "paper size")]
    [InlineData("documentTemplates", """{"pdfSettings":{"documentTitle":"LONG5000"}}""", "title must be")]
    [InlineData("documentTemplates", """{"pdfSettings":{"customHeaderText":"LONG50000"}}""", "header text")]
    [InlineData("documentTemplates", """{"pdfSettings":{"customFooterText":"LONG50000"}}""", "footer text")]
    [InlineData("documentTemplates", """{"pdfSettings":{"taxRegistrationNumber":"LONG5000"}}""", "Tax registration")]
    [InlineData("documentTemplates", """{"pdfSettings":{"bankDetails":"LONG50000"}}""", "Bank details")]
    [InlineData("documentTemplates", """{"pdfSettings":{"accentColorHex":"red"}}""", "Accent color")]
    [InlineData("emailTemplates", """{"name":""}""", "no name")]
    [InlineData("emailTemplates", """{"topic":""}""", "no topic")]
    [InlineData("emailTemplates", """{"templatePath":"../x.cshtml"}""", "TemplatePath")]
    [InlineData("emailTemplates", """{"headingExpression":"LONG100000"}""", "Heading")]
    [InlineData("emailTemplates", """{"bodyContent":"LONG100000"}""", "Body")]
    [InlineData("emailTemplates", """{"ctaLabelExpression":"LONG100000"}""", "CTA label")]
    [InlineData("emailTemplates", """{"ctaUrlExpression":"LONG100000"}""", "CTA URL")]
    [InlineData("emailTemplates", """{"footerCopyExpression":"LONG100000"}""", "Footer")]
    public async Task WrongValueInTheFile_IsRefused(string list, string change, string message)
    {
        var ids = await SeedItemsAsync(old: false);
        foreach (var n in new[] { 1000000, 100000, 50000, 5000 }) change = change.Replace($"LONG{n}", new string('x', n));
        var item = JsonNode.Parse(change)!.AsObject();
        item["id"] = ids[list];
        var file = new JsonObject { ["storeKey"] = "default", [list] = new JsonArray(item) }.ToJsonString();
        foreach (var dryRun in new[] { true, false })
        {
            var r = await ImportAsync(file, dryRun);
            r.Success.ShouldBeFalse();
            string.Join(" ", r.Messages.Select(m => m.Message)).ShouldContain(message);
        }
    }

    /// <summary>Old values that are wrong today stay as they are when the file changes something beside them.</summary>
    [Fact]
    public async Task OldWrongValues_Stay_WhenSomethingElseChanges()
    {
        var ids = await SeedItemsAsync(old: true);
        var before = JsonNode.Parse(await ExportJsonAsync())!;
        var change = new Dictionary<string, string> { ["taxGroups"] = "name", ["markets"] = "name", ["customOrderStatuses"] = "name", ["returnReasons"] = "description", ["documentTemplates"] = "description", ["emailTemplates"] = "description" };
        var file = new JsonObject { ["storeKey"] = "default" };
        foreach (var (list, key) in change) file[list] = new JsonArray(new JsonObject { ["id"] = ids[list], [key] = "Other" });
        Ok(await ImportAsync(file.ToJsonString())).UpdateCount.ShouldBe(6);
        var after = JsonNode.Parse(await ExportJsonAsync())!;
        foreach (var (list, key) in change)
        {
            before[list]![0]![key] = "Other";
            after[list]!.ToJsonString().ShouldBe(before[list]!.ToJsonString(), list);
        }
    }

    /// <summary>A rate without a country, with the old country as its region, reads like the old rate in the comparison.</summary>
    [Theory]
    [InlineData("""{"countryCode":null,"regionCode":"FR","taxPercentage":20}""")]
    [InlineData("""{"countryCode":null,"regionCode":"FR"}""")]
    public async Task RateWithoutACountry_IsAnError_AlsoWhenItReadsLikeAnotherRate(string rate)
    {
        var ids = await SeedItemsAsync(old: false);
        var r = await ImportAsync($$"""{"storeKey":"default","taxGroups":[{"id":"{{ids["taxGroups"]}}","name":"New name","rates":[{{rate}}]}]}""");
        r.Success.ShouldBeFalse();
        r.Messages.ShouldContain(m => m.Message == "Tax group 'New name' has a regional rate with the invalid country code ''.");
    }

    /// <summary>Two old defaults of one kind; the file changes the text of one and says nothing about defaults.</summary>
    [Fact]
    public async Task TwoOldDefaultDocuments_GiveAWarning_WhenTheFileDoesNotMentionDefaults()
    {
        var a = new DocumentTemplate { Name = "A", Alias = "a", ViewPath = View, IsDefault = true, SortOrder = 5 };
        var b = new DocumentTemplate { Name = "B", Alias = "b", ViewPath = View, IsDefault = true, SortOrder = 0 };
        var store = await SeedStoreAsync(a, b);
        await using (var db = fixture.CreateDbContext()) { foreach (var t in db.DocumentTemplates) t.StoreId = store; await db.SaveChangesAsync(); }
        var r = Ok(await ImportAsync($$"""{"storeKey":"default","documentTemplates":[{"id":"{{a.Id}}","description":"Text"}]}"""));
        await using var check = fixture.CreateDbContext();
        (await check.DocumentTemplates.SingleAsync(t => t.IsDefault)).Alias.ShouldBe("a");
        r.Warnings.ShouldHaveSingleItem().ShouldContain("Only 'A' is kept as the default.");
        r.Items.Select(i => (i.EntityKey, i.ChangeType)).ShouldBe([("a", "Update"), ("b", "Update")], ignoreOrder: true);
    }

    /// <summary>Missing rights are found although an old wrong value is beside the change.</summary>
    [Fact]
    public async Task Permissions_AreCheckedBesideOldWrongValues()
    {
        var ids = await SeedItemsAsync(old: true);
        await using (var db = fixture.CreateDbContext())
        {
            var store = await db.MerchelloStores.SingleAsync();
            store.Checkout.CustomScriptUrl = "https://old.example/a.js";
            store.Checkout.PrimaryColor = "blue";
            db.Entry(store).Property(x => x.Checkout).IsModified = true;
            await db.SaveChangesAsync();
        }

        var none = new ConfigSyncImportContext { CanChangeSettings = false, CanChangeMarkets = false, CanChangeTaxGroups = false, CanChangeAdministratorSettings = false, CanSeeMarkets = false };
        var noAdmin = new ConfigSyncImportContext { CanChangeAdministratorSettings = false };
        foreach (var list in Lists)
        {
            var key = list == "returnReasons" ? "description" : "name";
            await RefusedAsync($$"""{"storeKey":"default","{{list}}":[{"id":"{{ids[list]}}","{{key}}":"Other"}]}""", none);
        }

        await RefusedAsync($$"""{"storeKey":"default","taxGroups":[{"id":"{{ids["taxGroups"]}}","rates":[]}]}""", none);
        await RefusedAsync("""{"storeKey":"default","storeSettings":{"lowStockThreshold":9}}""", none);
        foreach (var script in new[] { "null", "\"\"", "\"/js/a.js\"" })
            await RefusedAsync("""{"storeKey":"default","storeSettings":{"checkout":{"accentColor":"#112233","customScriptUrl":SCRIPT}}}""".Replace("SCRIPT", script), noAdmin);
        await RefusedAsync("""{"storeKey":"default","storeSettings":{"checkout":{"CUSTOMSCRIPTURL":"/js/a.js"}}}""", noAdmin);
        (await RunAsync("""{"storeKey":"default","storeSettings":{"checkout":{"accentColor":"#112233"}}}""", noAdmin, false)).Success.ShouldBeTrue();
        await using var check = fixture.CreateDbContext();
        (await check.MerchelloStores.SingleAsync()).Checkout.CustomScriptUrl.ShouldBe("https://old.example/a.js");

        async Task RefusedAsync(string file, ConfigSyncImportContext context)
        {
            var r = await RunAsync(file, context, false);
            r.Success.ShouldBeFalse(file);
            r.Messages.ShouldAllBe(m => m is ConfigSyncPermissionMessage, file);
            var preview = await RunAsync(file, context, true);
            preview.Success.ShouldBeTrue(file);
            preview.ResultObject!.Warnings.ShouldNotBeEmpty(file);
        }
    }

    /// <summary>A site without a store row and with two warehouses, and files that 2.14.2 wrote.</summary>
    [Theory]
    [InlineData("samples/1.json", StoreMode.Advanced)]
    [InlineData("samples/3.json", StoreMode.Advanced)]
    [InlineData("samples/5.json")]
    [InlineData("windows/de.json")]
    [InlineData("own export")]
    public async Task SiteWithoutAStoreRow_AcceptsSimpleMode_WithAWarningAboutItsWarehouses(string name, StoreMode mode = StoreMode.Simple)
    {
        await using (var db = Reset()) { db.AddRange(new Warehouse { Name = "A" }, new Warehouse { Name = "B" }); await db.SaveChangesAsync(); }
        var file = name == "own export" ? await ExportJsonAsync()
            : await File.ReadAllTextAsync(Path.Combine(RepositoryRoot.Path, "src", "Merchello.Tests", "ConfigSync", "Released-2.14.2", name));
        foreach (var dryRun in new[] { true, false })
        {
            Ok(await ImportAsync(file, dryRun)).Warnings
                .Count(w => w.Contains("This site has 2 warehouses") && w.Contains("switch to Advanced Mode"))
                .ShouldBe(mode == StoreMode.Simple ? 1 : 0);
        }

        await using var check = fixture.CreateDbContext();
        (await check.MerchelloStores.SingleAsync()).StoreMode.ShouldBe(mode);
        Ok(await ImportAsync(file)).Warnings.ShouldNotContain(w => w.Contains("warehouses"));
    }

    /// <summary>What a new item gets for what the file does not say.</summary>
    [Fact]
    public async Task NewItems_GetTheDefaults()
    {
        await SeedStoreAsync();
        var r = Ok(await ImportAsync("""{"storeKey":"default","markets":[{"name":"M","alias":"m"}],"customOrderStatuses":[{"name":"S","alias":"s"}],"returnReasons":[{"name":"R"}],"documentTemplates":[{"name":"D","alias":"d","viewPath":"~/Views/Merchello/Print/A.cshtml","pdfSettings":{}}],"emailTemplates":[{"name":"E","topic":"order.created","templatePath":"Order.cshtml"}],"taxGroups":[{"name":"T","taxPercentage":5}]}"""));
        r.CreateCount.ShouldBe(6);
        await using var db = fixture.CreateDbContext();
        var pdf = (await db.DocumentTemplates.SingleAsync()).PdfSettings;
        JsonSerializer.Serialize(pdf).ShouldBe(JsonSerializer.Serialize(new DocumentTemplatePdfSettings()));
    }

    private Task<CrudResult<ConfigSyncDiffResultDto>> RunAsync(string json, ConfigSyncImportContext context, bool dryRun)
    {
        var scope = fixture.CreateScope();
        return Service(scope).ImportAsync(new ConfigSyncImportRequestDto { Snapshot = JsonSerializer.Deserialize<StoreConfigSnapshotDto>(json, Web)!, DryRun = dryRun, Context = context });
    }

    private async Task<Dictionary<string, string>> SeedItemsAsync(bool old)
    {
        var group = new TaxGroup { Name = "T", TaxPercentage = old ? 101 : 19 };
        var market = new Market { Name = "M", Alias = "m", CurrencyCode = old ? "€" : "EUR" };
        market.Countries.Add(new MarketCountry { MarketId = market.Id, CountryCode = old ? "X" : "FR" });
        var status = new CustomOrderStatus { Name = "S", Alias = "s" };
        var reason = new ReturnReason { Name = "R" };
        var document = new DocumentTemplate { Name = "D", Alias = old ? "d d" : "d", ViewPath = old ? "/etc/d.cshtml" : View, OutputFormat = DocumentOutputFormat.Html, TemplateContent = "Nope", PdfSettings = old ? new DocumentTemplatePdfSettings { AccentColorHex = "blue" } : null };
        var email = new Core.Email.Models.EmailConfiguration { Name = "E", Topic = "order.created", TemplatePath = old ? "../E.cshtml" : "E.cshtml", ToExpression = "a" };
        var store = await SeedStoreAsync(group, new TaxGroupRate { TaxGroupId = group.Id, CountryCode = old ? "X" : "FR", TaxPercentage = old ? 102 : 20 }, market, status, reason, document, email);
        await using var db = fixture.CreateDbContext();
        (await db.Markets.SingleAsync()).StoreId = (await db.CustomOrderStatuses.SingleAsync()).StoreId = (await db.ReturnReasons.SingleAsync()).StoreId =
            (await db.DocumentTemplates.SingleAsync()).StoreId = (await db.EmailConfigurations.SingleAsync()).StoreId = store;
        await db.SaveChangesAsync();
        return new() { ["taxGroups"] = $"{group.Id}", ["markets"] = $"{market.Id}", ["customOrderStatuses"] = $"{status.Id}", ["returnReasons"] = $"{reason.Id}", ["documentTemplates"] = $"{document.Id}", ["emailTemplates"] = $"{email.Id}" };
    }

    private async Task<Guid> SeedStoreAsync(params object[] others)
    {
        await using var db = Reset();
        var store = new MerchelloStoreFactory().CreateStore("default", "Shop", "EUR", "DE", isDefault: true);
        db.Add(store);
        db.AddRange(others);
        await db.SaveChangesAsync();
        return store.Id;
    }

    private MerchelloDbContext Reset()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        return fixture.CreateDbContext();
    }

    private StoreConfigSyncService Service(IServiceScope scope) => ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider, _publisher.Object);

    private async Task<string> ExportJsonAsync()
    {
        using var scope = fixture.CreateScope();
        return JsonSerializer.Serialize(await Service(scope).ExportAsync(), Web);
    }

    private async Task<CrudResult<ConfigSyncDiffResultDto>> ImportAsync(string json, bool dryRun = false)
    {
        using var scope = fixture.CreateScope();
        return await Service(scope).ImportAsync(new ConfigSyncImportRequestDto { Snapshot = JsonSerializer.Deserialize<StoreConfigSnapshotDto>(json, Web)!, DryRun = dryRun });
    }

    private static T Ok<T>(CrudResult<T> result)
    {
        result.Success.ShouldBeTrue(string.Join(" ", result.Messages.Select(m => m.Message)));
        return result.ResultObject!;
    }
}
