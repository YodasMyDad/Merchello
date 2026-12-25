using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Data;
using Merchello.Core.Email.Models;
using Merchello.Core.Markets.Models;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.ConfigSync;

/// <summary>A file does not have to be complete: an import changes and checks only what the file says.</summary>
[Collection("Integration Tests")]
public class ConfigSyncPartialFileTests(ServiceTestFixture fixture, ITestOutputHelper output) : IClassFixture<ServiceTestFixture>
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Random parts of a file are missing. Every missing setting must stay, every other one must arrive.</summary>
    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(6)]
    public async Task SettingThatIsNotInTheFile_Stays_AtEveryLevel(int seed)
    {
        var random = new Random(seed);
        await using (var db = Reset()) await ConfigSyncSampleData.SeedAsync(db, seed, idSalt: "same");
        var source = JsonNode.Parse(await ExportJsonAsync())!.AsObject();
        await using (var db = Reset()) await ConfigSyncSampleData.SeedAsync(db, seed + 50, idSalt: "same");
        var target = JsonNode.Parse(await ExportJsonAsync())!.AsObject();
        Remove(source["storeSettings"]!.AsObject());
        foreach (var list in Lists)
        foreach (var item in source[list]!.AsArray())
            Remove(item!.AsObject());

        var file = source.ToJsonString();
        var preview = Ok(await ImportAsync(file, dryRun: true));
        var import = Ok(await ImportAsync(file));
        JsonSerializer.Serialize(preview.Items).ShouldBe(JsonSerializer.Serialize(import.Items));
        var after = JsonNode.Parse(await ExportJsonAsync())!.AsObject();

        var wrong = new List<string>();
        Compare(source["storeSettings"]!.AsObject(), target["storeSettings"]!.AsObject(), after["storeSettings"]!.AsObject(), "storeSettings", wrong);
        foreach (var list in Lists)
        foreach (var item in source[list]!.AsArray().Select(x => x!.AsObject()))
        {
            var id = item["id"]!.GetValue<string>();
            var old = Find(target, list, id);
            if (old == null) continue;
            Compare(item, old, Find(after, list, id)!, $"{list}/{old["alias"] ?? old["name"]}", wrong);
        }

        foreach (var w in wrong) output.WriteLine(w);
        wrong.ShouldBeEmpty();
        Ok(await ImportAsync(file)).Items.ShouldAllBe(i => i.ChangeType == "Unchanged");

        void Remove(JsonObject o)
        {
            foreach (var (key, value) in o.ToList())
            {
                if (key is "id" or "storeKey") continue;
                if (random.Next(2) == 0) o.Remove(key);
                else if (value is JsonObject inner) Remove(inner);
            }
        }
    }

    private static readonly string[] Lists = ["taxGroups", "markets", "customOrderStatuses", "returnReasons", "documentTemplates", "emailTemplates"];

    private static JsonObject? Find(JsonObject root, string list, string id) =>
        root[list]!.AsArray().Select(x => x!.AsObject()).FirstOrDefault(x => x["id"]!.GetValue<string>() == id);

    private static void Compare(JsonObject file, JsonObject before, JsonObject after, string path, List<string> wrong)
    {
        foreach (var (key, now) in after)
        {
            var p = $"{path}.{key}";
            if (file.TryGetPropertyValue(key, out var wanted) && wanted is JsonObject a && before[key] is JsonObject b && now is JsonObject c) { Compare(a, b, c, p, wrong); continue; }
            var expected = file.ContainsKey(key) ? file[key] : before[key];
            if (key == "pdfSettings" && before[key] == null) continue;
            // IDs of rates stay those of the target. Null: checked by hand.
            if (key is "rates" && file.ContainsKey(key)) { if (Rates(expected) != Rates(now)) wrong.Add($"{p}: {Rates(expected)} != {Rates(now)}"); continue; }
            if ((expected?.ToJsonString() ?? "null") != (now?.ToJsonString() ?? "null"))
                wrong.Add($"{p}: file={(file.ContainsKey(key) ? file[key]?.ToJsonString() ?? "null" : "MISSING")} before={before[key]?.ToJsonString() ?? "null"} after={now?.ToJsonString() ?? "null"}");
        }

        static string Rates(JsonNode? n) => string.Join(",", n!.AsArray().Select(r => $"{r!["countryCode"]}/{r["regionCode"]}={r["taxPercentage"]!.GetValue<decimal>():0.####}"));
    }

    /// <summary>docs: "When the file marks one, that one becomes the default."</summary>
    [Fact]
    public async Task DefaultMarketOfTheFile_Wins_WhenTheFileDoesNotMentionThatOfTheOldOne()
    {
        var (a, b) = await SeedTwoMarketsAsync();
        var file = $$"""{"storeKey":"default","markets":[{"id":"{{a}}","name":"A","alias":"a","currencyCode":"EUR"},{"id":"{{b}}","name":"B","alias":"b","currencyCode":"USD","isDefault":true}]}""";

        var result = Ok(await ImportAsync(file));

        output.WriteLine(string.Join("\n", result.Warnings));
        await using var db = fixture.CreateDbContext();
        (await db.Markets.SingleAsync(m => m.IsDefault)).Alias.ShouldBe("b");
    }

    [Fact]
    public async Task DefaultDocumentOfTheFile_Wins_WhenTheFileDoesNotMentionThatOfTheOldOne()
    {
        var a = new DocumentTemplate { Name = "A", Alias = "a", ViewPath = "~/Views/Merchello/Print/A.cshtml", TemplateType = DocumentTemplateType.Print, OutputFormat = DocumentOutputFormat.Pdf, IsDefault = true, SortOrder = 0 };
        var b = new DocumentTemplate { Name = "B", Alias = "b", ViewPath = "~/Views/Merchello/Print/A.cshtml", TemplateType = DocumentTemplateType.Print, OutputFormat = DocumentOutputFormat.Pdf, SortOrder = 1 };
        var store = await SeedStoreAsync(a, b);
        a.StoreId = b.StoreId = store;
        var file = $$"""{"storeKey":"default","documentTemplates":[{"id":"{{a.Id}}","name":"A","alias":"a","entityType":"Invoice","templateType":"Print","outputFormat":"Pdf","viewPath":"~/Views/Merchello/Print/A.cshtml"},{"id":"{{b.Id}}","name":"B","alias":"b","entityType":"Invoice","templateType":"Print","outputFormat":"Pdf","viewPath":"~/Views/Merchello/Print/A.cshtml","isDefault":true}]}""";

        var result = Ok(await ImportAsync(file));

        output.WriteLine(string.Join("\n", result.Warnings));
        await using var db = fixture.CreateDbContext();
        (await db.DocumentTemplates.SingleAsync(m => m.IsDefault)).Alias.ShouldBe("b");
    }

    /// <summary>docs: "A setting that is not in the file stays as it is on the target."</summary>
    [Fact]
    public async Task RegionalRateWithoutItsPercentage_KeepsTheOneItHas()
    {
        var group = new TaxGroup { Name = "Standard", TaxPercentage = 19m };
        var rate = new TaxGroupRate { TaxGroupId = group.Id, CountryCode = "FR", TaxPercentage = 20m };
        await SeedStoreAsync(group, rate);

        var result = await ImportAsync($$"""{"storeKey":"default","taxGroups":[{"id":"{{group.Id}}","name":"Standard","rates":[{"countryCode":"FR"}]}]}""");

        output.WriteLine(JsonSerializer.Serialize(result.ResultObject));
        await using var db = fixture.CreateDbContext();
        (await db.TaxGroupRates.SingleAsync()).TaxPercentage.ShouldBe(20m);
        (await db.TaxGroups.SingleAsync()).TaxPercentage.ShouldBe(19m);
    }

    /// <summary>docs: "Only what changes is checked."</summary>
    [Theory]
    [InlineData("""{"storeKey":"default","storeSettings":{"storeKey":"default","showStockLevels":true}}""")]
    [InlineData("""{"storeKey":"default","storeSettings":{"storeKey":"default","showStockLevels":true,"checkout":{"accentColor":"#112233"}}}""")]
    public async Task OldValueThatTheFileDoesNotMention_DoesNotBlockAnotherSetting(string file)
    {
        var id = await SeedStoreAsync();
        await using (var db = fixture.CreateDbContext())
        {
            var store = await db.MerchelloStores.SingleAsync(s => s.Id == id);
            store.Checkout.PrimaryColor = "blue";
            db.Entry(store).Property(x => x.Checkout).IsModified = true;
            await db.SaveChangesAsync();
        }

        var result = await ImportAsync(file);

        result.Success.ShouldBeTrue(string.Join(" ", result.Messages.Select(m => m.Message)));
    }

    /// <summary>
    /// Every checked setting: a wrong value is refused when the file brings it, and does not stand in the way of another change
    /// when the store has it already.
    /// </summary>
    [Theory]
    [InlineData("storeCurrencyCode", "\"EU\"")]
    [InlineData("defaultShippingCountry", "\"D\"")]
    [InlineData("invoiceNumberPrefix", "\"123456789012345678901\"", false)]
    [InlineData("invoiceNumberTemplate", "text of 101", false)]
    [InlineData("priceFreezeDurationMinutes", "0")]
    [InlineData("homeTaxCountryCode", "\"D\"")]
    [InlineData("orderRoundingMode", "\"?\"", false)]
    [InlineData("discountSelectionMode", "\"?\"", false)]
    [InlineData("taxCalculationSource", "\"?\"", false)]
    [InlineData("measurementSystem", "\"?\"", false)]
    [InlineData("storeMode", "\"?\"", false)]
    [InlineData("checkout.headerBackgroundColor", "\"blue\"")]
    [InlineData("checkout.primaryColor", "\"blue\"")]
    [InlineData("checkout.accentColor", "\"blue\"")]
    [InlineData("checkout.backgroundColor", "\"blue\"")]
    [InlineData("checkout.textColor", "\"blue\"")]
    [InlineData("checkout.errorColor", "\"blue\"")]
    [InlineData("checkout.logoMaxWidth", "2000")]
    [InlineData("checkout.headingFontFamily", "\"a;b\"")]
    [InlineData("checkout.bodyFontFamily", "\"a;b\"")]
    [InlineData("checkout.logoPosition", "99")]
    [InlineData("checkout.expressCheckoutLayout", "99")]
    [InlineData("checkout.guestCheckoutPolicy", "99")]
    [InlineData("checkout.companyFieldMode", "99")]
    [InlineData("checkout.confirmationRedirectUrl", "\"https://other.example/\"")]
    [InlineData("checkout.customScriptUrl", "\"https://other.example/a.js\"")]
    [InlineData("policies.termsUrl", "\"javascript:x\"")]
    [InlineData("policies.privacyUrl", "\"javascript:x\"")]
    [InlineData("policies.refundPolicyUrl", "\"javascript:x\"")]
    [InlineData("policies.shippingPolicyUrl", "\"javascript:x\"")]
    [InlineData("policies.taxRegistrationNumber", "text of 101")]
    [InlineData("policies.documentFooterNotes", "text of 1001")]
    [InlineData("abandonedCheckout.abandonmentThresholdHours", "1000")]
    [InlineData("abandonedCheckout.recoveryExpiryDays", "1000")]
    [InlineData("abandonedCheckout.checkIntervalMinutes", "2000")]
    [InlineData("abandonedCheckout.firstEmailDelayHours", "1000")]
    [InlineData("abandonedCheckout.reminderEmailDelayHours", "1000")]
    [InlineData("abandonedCheckout.finalEmailDelayHours", "1000")]
    [InlineData("abandonedCheckout.maxRecoveryEmails", "9")]
    [InlineData("invoiceReminders.reminderDaysBeforeDue", "1000")]
    [InlineData("invoiceReminders.overdueReminderIntervalDays", "1000")]
    [InlineData("invoiceReminders.maxOverdueReminders", "1000")]
    [InlineData("invoiceReminders.checkIntervalHours", "1000")]
    [InlineData("backInStock.minimumAvailableStock", "20000")]
    [InlineData("backInStock.notificationBatchSize", "20000")]
    [InlineData("backInStock.maxNotificationsPerRun", "20000")]
    [InlineData("backInStock.expireAfterDays", "20000")]
    [InlineData("returns.returnWindowDays", "20000")]
    [InlineData("returns.defaultRestockingFeePercentage", "101")]
    [InlineData("returns.returnAddressOverride", "text of 2001")]
    [InlineData("emailBranding.headerBackgroundColor", "\"blue\"")]
    [InlineData("emailBranding.defaultFooterText", "text of 1001")]
    [InlineData("emailBranding.logoMaxWidth", "1000")]
    [InlineData("emailBranding.socialLinks", """[{"label":"X","url":"ftp://x"}]""")]
    [InlineData("emailBranding.theme.primaryColor", "\"blue\"")]
    [InlineData("emailBranding.theme.textColor", "\"blue\"")]
    [InlineData("emailBranding.theme.backgroundColor", "\"blue\"")]
    [InlineData("emailBranding.theme.secondaryTextColor", "\"blue\"")]
    [InlineData("emailBranding.theme.contentBackgroundColor", "\"blue\"")]
    [InlineData("emailBranding.theme.fontFamily", "\"a;b\"")]
    public async Task WrongSetting_IsRefusedOnlyWhenItChanges(string path, string value, bool canBeInTheStore = true)
    {
        if (value.StartsWith("text of ", StringComparison.Ordinal))
        {
            value = $"\"{new string('x', int.Parse(value["text of ".Length..]))}\"";
        }

        var id = await SeedStoreAsync();
        var names = path.Split('.');
        var file = $$"""{"storeKey":"default","storeSettings":{{names.Reverse().Aggregate(value, (inner, name) => $$"""{"{{name}}":{{inner}}}""")}}}""";
        (await ImportAsync(file)).Messages.ShouldHaveSingleItem();
        if (!canBeInTheStore)
        {
            return;
        }

        await using (var db = fixture.CreateDbContext())
        {
            var entry = db.Entry(await db.MerchelloStores.SingleAsync(s => s.Id == id));
            object owner = entry.Entity;
            for (var i = 0; i < names.Length; i++)
            {
                var name = names[i] == "emailBranding" ? "Email" : $"{char.ToUpperInvariant(names[i][0])}{names[i][1..]}";
                var property = owner.GetType().GetProperty(name)!;
                if (i == 0)
                {
                    entry.Property(name).IsModified = true;
                }

                if (i == names.Length - 1)
                {
                    property.SetValue(owner, JsonSerializer.Deserialize(value, property.PropertyType, Web));
                }
                else
                {
                    owner = property.GetValue(owner)!;
                }
            }

            await db.SaveChangesAsync();
        }

        var before = JsonNode.Parse(await ExportJsonAsync())!["storeSettings"]!.AsObject();
        Ok(await ImportAsync("""{"storeKey":"default","storeSettings":{"showStockLevels":true,"lowStockThreshold":3}}""")).UpdateCount.ShouldBe(1);
        var after = JsonNode.Parse(await ExportJsonAsync())!["storeSettings"]!.AsObject();
        after["lowStockThreshold"]!.GetValue<int>().ShouldBe(3);
        foreach (var setting in new[] { "showStockLevels", "lowStockThreshold" })
        {
            before.Remove(setting);
            after.Remove(setting);
        }

        after.ToJsonString().ShouldBe(before.ToJsonString());
    }

    /// <summary>The rule is about four settings together.</summary>
    [Fact]
    public async Task SelfServiceReturnsWithoutAResolution_AreRefusedOnlyWhenOneOfTheirSettingsChanges()
    {
        const string wrong = """{"storeKey":"default","storeSettings":{"returns":{"enableCustomerSelfServiceReturns":true,"allowRefundResolution":false,"allowStoreCreditResolution":false,"allowExchangeResolution":false}}}""";
        var id = await SeedStoreAsync();
        (await ImportAsync(wrong)).Messages.ShouldHaveSingleItem().Message!.ShouldContain("at least one return resolution");
        await using (var db = fixture.CreateDbContext())
        {
            var store = await db.MerchelloStores.SingleAsync(s => s.Id == id);
            store.Returns.EnableCustomerSelfServiceReturns = true;
            store.Returns.AllowRefundResolution = store.Returns.AllowStoreCreditResolution = store.Returns.AllowExchangeResolution = false;
            db.Entry(store).Property(x => x.Returns).IsModified = true;
            await db.SaveChangesAsync();
        }

        Ok(await ImportAsync("""{"storeKey":"default","storeSettings":{"returns":{"returnWindowDays":7}}}""")).UpdateCount.ShouldBe(1);
    }

    [Fact]
    public async Task WrongValueOfAnItem_IsRefusedOnlyWhenItChanges()
    {
        var store = await SeedStoreAsync(
            new Market { Name = "Europe", Alias = "eu", CurrencyCode = "€" },
            new DocumentTemplate { Name = "Slip", Alias = "slip", ViewPath = "~/Views/Merchello/Print/A.cshtml", PdfSettings = new DocumentTemplatePdfSettings { AccentColorHex = "blue" } },
            new EmailConfiguration { Name = "Order", Topic = "order.created", TemplatePath = "../Order.cshtml", ToExpression = "a" },
            new TaxGroup { Name = "Standard", TaxPercentage = 101m });
        await using (var db = fixture.CreateDbContext())
        {
            (await db.Markets.SingleAsync()).StoreId = (await db.DocumentTemplates.SingleAsync()).StoreId = (await db.EmailConfigurations.SingleAsync()).StoreId = store;
            await db.SaveChangesAsync();
        }

        var file = JsonNode.Parse(await ExportJsonAsync())!.AsObject();
        file.Remove("storeSettings");
        file["markets"]![0]!["sortOrder"] = 7;
        file["documentTemplates"]![0]!["pdfSettings"]!["documentTitle"] = "Title";
        file["emailTemplates"]![0]!["description"] = "Text";
        file["taxGroups"]![0]!["name"] = "Normal";
        Ok(await ImportAsync(file.ToJsonString())).UpdateCount.ShouldBe(4);

        file["markets"]![0]!["currencyCode"] = "$";
        file["documentTemplates"]![0]!["pdfSettings"]!["accentColorHex"] = "red";
        file["emailTemplates"]![0]!["templatePath"] = "../Other.cshtml";
        file["taxGroups"]![0]!["taxPercentage"] = 102;
        (await ImportAsync(file.ToJsonString())).Messages.Count.ShouldBe(4);
    }

    /// <summary>A percentage of zero is a real tax rate, so it must never come from a gap in the file.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewTaxRateWithoutItsPercentage_IsRefused(bool dryRun)
    {
        var group = new TaxGroup { Name = "Standard", TaxPercentage = 19m };
        await SeedStoreAsync(group, new TaxGroupRate { TaxGroupId = group.Id, CountryCode = "US", RegionCode = "NY", TaxPercentage = 8m });

        var result = await ImportAsync(
            $$"""{"storeKey":"default","taxGroups":[{"id":"{{group.Id}}","rates":[{"countryCode":"us","regionCode":"ny"},{"countryCode":"us","regionCode":"ca"},{"countryCode":"FR"}]},{"name":"Reduced"}]}""",
            dryRun);

        result.Messages.Select(m => m.Message).ShouldBe(
        [
            "Tax group 'Standard' has the new regional rate 'US-CA' without a tax percentage. Add its 'taxPercentage' to the file.",
            "Tax group 'Standard' has the new regional rate 'FR' without a tax percentage. Add its 'taxPercentage' to the file.",
            "The new tax group 'Reduced' has no tax percentage. Add its 'taxPercentage' to the file."
        ]);
        await using var db = fixture.CreateDbContext();
        (await db.TaxGroupRates.SingleAsync()).TaxPercentage.ShouldBe(8m);
    }

    [Fact]
    public async Task ZeroPercent_IsAcceptedWhenTheFileSaysIt()
    {
        await SeedStoreAsync();

        Ok(await ImportAsync("""{"storeKey":"default","taxGroups":[{"name":"Zero","taxPercentage":0,"rates":[{"countryCode":"FR","taxPercentage":0}]}]}"""));

        await using var db = fixture.CreateDbContext();
        (await db.TaxGroups.Include(g => g.Rates).SingleAsync()).Rates.ShouldHaveSingleItem().TaxPercentage.ShouldBe(0m);
    }

    /// <summary>The other numbers have the default of the Backoffice when a new item does not mention them.</summary>
    [Fact]
    public async Task NewItemWithoutItsOtherNumbers_GetsTheDefaults()
    {
        await using (Reset()) { }

        Ok(await ImportAsync("""{"storeKey":"default","storeSettings":{"storeCurrencyCode":"EUR","checkout":{},"abandonedCheckout":{},"invoiceReminders":{},"backInStock":{},"returns":{},"emailBranding":{}},"markets":[{"name":"Europe","alias":"eu","currencyCode":"EUR"}]}"""));

        await using var db = fixture.CreateDbContext();
        var store = await db.MerchelloStores.SingleAsync();
        var created = new MerchelloStoreFactory().CreateStore("default", "default", "EUR", null, isDefault: true);
        foreach (var name in new[] { "LowStockThreshold", "PriceFreezeDurationMinutes", "Checkout", "AbandonedCheckout", "InvoiceReminders", "BackInStock", "Returns", "Email" })
        {
            var property = store.GetType().GetProperty(name)!;
            JsonSerializer.Serialize(property.GetValue(store)).ShouldBe(JsonSerializer.Serialize(property.GetValue(created)), name);
        }

        var market = await db.Markets.SingleAsync();
        (market.PercentageAdjustment, market.IsActive).ShouldBe((0m, true));
    }

    private async Task<(Guid A, Guid B)> SeedTwoMarketsAsync()
    {
        var store = await SeedStoreAsync();
        var a = new Market { StoreId = store, Name = "A", Alias = "a", CurrencyCode = "EUR", IsDefault = true };
        var b = new Market { StoreId = store, Name = "B", Alias = "b", CurrencyCode = "USD" };
        await using var db = fixture.CreateDbContext();
        db.AddRange(a, b);
        await db.SaveChangesAsync();
        return (a.Id, b.Id);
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

    private StoreConfigSyncService Service(IServiceScope scope) => ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider);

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
