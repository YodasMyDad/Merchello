using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Data;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.ConfigSync;

/// <summary>Whole configurations go from one site to another and arrive complete, whatever the version or the database.</summary>
[Collection("Integration Tests")]
public class ConfigSyncRoundTripTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Release 2.14.2 did not export these.</summary>
    private static readonly string[] UnknownToOldFiles = ["StoreName", "StoreLogoMediaKey", ".Ucp.", "ShippingPricesIncludeTax", "AttachmentAliases", "FinishedRetentionDays"];

    private static readonly string[] LeftOut =
    [
        ".IsActive", ".SortOrder", "RestrictCatalog", "RestrictWarehouses", "AllowedUserGroupKeys", "DefaultWarehouseId", "SetupCompleted",
        "GettingStartedDismissed", "StoreEmail", "StorePhone", "StoreAddress", "StoreWebsiteUrl", "SigningSecret", ".Mcp.", "DefaultFrom", "DefaultReplyTo",
        "StoreName", "StoreLogoMediaKey", ".Ucp.", "PublicBaseUrl", "Domains", "StoreProducts", "StoreWarehouses"
    ];

    private static readonly string[] LeftOutEmail = [".TotalSent", ".TotalFailed", ".ExtendedData", ".Products"];

    [Theory]
    [InlineData(1, "empty"), InlineData(3, "empty"), InlineData(5, "empty")]
    [InlineData(1, "same"), InlineData(3, "same"), InlineData(5, "same")]
    [InlineData(1, "other"), InlineData(3, "other"), InlineData(5, "other")]
    public async Task FileOfRelease2142_ChangesWhatItHas_AndNothingElse(int seed, string target)
    {
        await using (var db = Reset())
        {
            if (target == "same") await ConfigSyncSampleData.SeedAsync(db, seed);
            if (target == "other") await ConfigSyncSampleData.SeedAsync(db, seed + 100);
        }

        var before = await DumpAsync(fixture);
        Ok(await ImportAsync(fixture, await File.ReadAllTextAsync(
            Path.Combine(RepositoryRoot.Path, "src", "Merchello.Tests", "ConfigSync", "Released-2.14.2", "samples", $"{seed}.json"))));

        var after = await DumpAsync(fixture);
        if (target == "same")
        {
            // Release 2.14.2 writes these as US and USD when the store has none.
            ConfigSyncSampleData.Diff(before, after).Where(x => !IsKnown(x)).ShouldBeEmpty();
            return;
        }

        await using (var db = Reset()) await ConfigSyncSampleData.SeedAsync(db, seed);
        var source = await DumpAsync(fixture);
        var known = ConfigSyncSampleData.Diff(source, after).Where(x => !IsLeftOut(x) && !UnknownToOldFiles.Any(x.Contains)).ToList();
        // null in an old file does not say "none".
        known.RemoveAll(x => x.Contains("HomeTaxCountryCode: <null>"));
        // The market of the store may stay the default when the file has none; a store market keeps "store:" ShippingPricesIncludeTax.
        if (target == "other") known.RemoveAll(x => x.Contains(": - =>"));
        known.ShouldBeEmpty();
        if (target == "other")
        {
            ConfigSyncSampleData.Diff(before, after).Where(x => !x.StartsWith("store:default.ShippingPricesIncludeTax") && UnknownToOldFiles.Any(x.Contains)).ShouldBeEmpty("an old file does not know these");
        }
    }

    [SqlServerTheory]
    [Trait("Category", SqlServerTestCollection.Category)]
    [InlineData(1), InlineData(2), InlineData(5), InlineData(7)]
    public async Task RoundTrip_BetweenBothDatabases(int seed)
    {
        using var sqlServer = new SqlServerServiceTestFixture();
        foreach (var (from, to) in new[] { (fixture, (ServiceTestFixture)sqlServer), (sqlServer, fixture) })
        foreach (var other in new[] { false, true })
        {
            from.ResetDatabase();
            to.ResetDatabase();
            await using (var db = from.CreateDbContext()) await ConfigSyncSampleData.SeedAsync(db, seed);
            if (other) await using (var db = to.CreateDbContext()) await ConfigSyncSampleData.SeedAsync(db, seed + 50);
            var source = await DumpAsync(from);
            var file = await ExportJsonAsync(from);

            var preview = Ok(await ImportAsync(to, file, dryRun: true));
            var import = Ok(await ImportAsync(to, file));
            JsonSerializer.Serialize(preview.Items).ShouldBe(JsonSerializer.Serialize(import.Items));

            ConfigSyncSampleData.Diff(source, await DumpAsync(to)).Where(x => !IsLeftOut(x) && !(other && x.Contains(": - =>"))).ShouldBeEmpty();
            Ok(await ImportAsync(to, file)).Items.ShouldAllBe(i => i.ChangeType == "Unchanged");
            if (!other)
            {
                Hash(await ExportJsonAsync(to)).ShouldBe(Hash(file));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repair_NeverChangesTheMarketOfAShopper(bool save)
    {
        var random = new Random(save ? 11 : 12);
        string[] names = ["a", "B", "ä", "Z", "_x", "k", "É", "e"];
        for (var round = 0; round < 40; round++)
        {
            Guid storeId;
            await using (var db = Reset())
            {
                var store = new MerchelloStoreFactory().CreateStore("default", "Shop", "EUR", "DE", isDefault: true);
                storeId = store.Id;
                db.Add(store);
                var used = names.OrderBy(_ => random.Next()).Take(5).ToList();
                foreach (var name in used)
                {
                    var market = new Market
                    {
                        StoreId = random.Next(3) == 0 ? null : storeId, Name = name, Alias = $"m{used.IndexOf(name)}", CurrencyCode = "EUR",
                        IsDefault = random.Next(3) > 0, IsActive = random.Next(4) > 0, SortOrder = random.Next(2)
                    };
                    db.Add(market);
                    if (random.Next(2) == 0) db.Add(new MarketCountry { MarketId = market.Id, CountryCode = "FR" });
                }

                await db.SaveChangesAsync();
            }

            var before = await ResolveAsync();
            if (save)
            {
                await using var db = fixture.CreateDbContext();
                var market = await db.Markets.Include(m => m.Countries).OrderBy(m => m.IsDefault).ThenBy(m => m.Alias).FirstAsync();
                using var scope = StoreScope(storeId);
                Ok(await scope.ServiceProvider.GetRequiredService<IMarketService>().UpdateMarketAsync(market.Id, new UpdateMarketDto
                {
                    Name = market.Name, CurrencyCode = "EUR", IsDefault = market.IsDefault, IsActive = market.IsActive, SortOrder = market.SortOrder,
                    CountryCodes = market.Countries.Select(c => c.CountryCode).ToList()
                }));
            }
            else
            {
                Ok(await ImportAsync(fixture, await ExportJsonAsync(fixture)));
            }

            (await ResolveAsync()).ShouldBe(before, $"round {round}");
            await using var check = fixture.CreateDbContext();
            (await check.Markets.CountAsync(m => m.IsDefault)).ShouldBeLessThanOrEqualTo(1);

            async Task<string> ResolveAsync()
            {
                using var scope = StoreScope(storeId);
                await scope.ServiceProvider.GetRequiredService<ICacheService>().RemoveByTagAsync(Core.Constants.CacheTags.Markets);
                var service = scope.ServiceProvider.GetRequiredService<IMarketService>();
                return $"{(await service.ResolveMarketForCountryAsync("FR"))?.Name}|{(await service.ResolveMarketForCountryAsync("JP"))?.Name}|{(await service.ResolveMarketForCountryAsync(null))?.Name}";
            }
        }
    }

    [Fact]
    public async Task NullAnywhereInTheFile_IsAnErrorOrAccepted_NeverACrash()
    {
        await using (var db = Reset()) await ConfigSyncSampleData.SeedAsync(db, 3);
        var text = await ExportJsonAsync(fixture);
        var paths = new List<string>();
        Collect(JsonNode.Parse(text)!, paths);
        var crashes = new List<string>();
        foreach (var path in paths.Distinct())
        foreach (var mode in new[] { "null", "blank" })
        {
            var file = JsonNode.Parse(text)!;
            if (!Replace(file, path, mode)) continue;
            StoreConfigSnapshotDto dto;
            try { dto = file.Deserialize<StoreConfigSnapshotDto>(Web)!; }
            catch (JsonException) { continue; }

            try
            {
                using var scope = fixture.CreateScope();
                await Sync(scope).ImportAsync(new ConfigSyncImportRequestDto { Snapshot = dto, DryRun = true });
            }
            catch (Exception ex) { crashes.Add($"{path} {mode}: {ex.GetType().Name} {ex.Message}"); }
        }

        crashes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("market")]
    [InlineData("status")]
    [InlineData("document")]
    public async Task OwnExport_OfAStoreUpgradedFromVersion1_StillImports(string kind)
    {
        // Rows without a store are from before multi-store. The manual save only looks for the alias in rows with the same StoreId.
        await using (var db = Reset())
        {
            var store = new MerchelloStoreFactory().CreateStore("default", "Shop", "EUR", "DE", isDefault: true);
            db.Add(store);
            foreach (var id in new Guid?[] { null, store.Id })
            {
                db.Add(kind switch
                {
                    "market" => new Market { StoreId = id, Name = "EU " + id, Alias = "eu" },
                    "status" => new CustomOrderStatus { StoreId = id, Name = "S " + id, Alias = "s" },
                    _ => (object)new DocumentTemplate { StoreId = id, Name = "D " + id, Alias = "d" }
                });
            }

            await db.SaveChangesAsync();
        }

        Ok(await ImportAsync(fixture, await ExportJsonAsync(fixture)));
    }

    [Fact]
    public async Task ImportsOfTheSameFileAtTheSameTime_AllSucceed_WithoutDuplicates()
    {
        await using (var db = Reset()) await ConfigSyncSampleData.SeedAsync(db, 1);
        var file = await ExportJsonAsync(fixture);
        await using (var db = Reset()) await ConfigSyncSampleData.SeedAsync(db, 2);

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => ImportAsync(fixture, file))));

        results.ShouldAllBe(r => r.Success);
        results.Count(r => r.ResultObject!.UpdateCount + r.ResultObject.CreateCount > 0).ShouldBe(1);
        await using var check = fixture.CreateDbContext();
        (await check.TaxGroups.CountAsync()).ShouldBe(4);
        (await check.AuditTrailEntries.CountAsync(e => e.EntityType == "StoreConfiguration")).ShouldBe(6);
    }

    [Fact]
    public async Task ImportAndManualSaveOfTheSettings_AtTheSameTime()
    {
        await using (var db = Reset()) await ConfigSyncSampleData.SeedAsync(db, 1);
        var file = JsonNode.Parse(await ExportJsonAsync(fixture))!;
        for (var i = 0; i < 10; i++)
        {
            file["storeSettings"]!["lowStockThreshold"] = 100 + i;
            var save = Task.Run(async () =>
            {
                using var scope = fixture.CreateScope();
                var settings = ActivatorUtilities.CreateInstance<MerchelloStoreSettingsService>(scope.ServiceProvider);
                var configuration = await settings.GetStoreConfigurationAsync();
                configuration.Store.Phone = $"{i}";
                return (await settings.SaveStoreConfigurationAsync(configuration)).Success;
            });
            var import = Task.Run(() => ImportAsync(fixture, file.ToJsonString()));
            await Task.WhenAll(save, import);
            Ok(await import);
        }
    }

    [Fact]
    public async Task Cancelled_LeavesNothing_AndOneAuditEntry()
    {
        await using (var db = Reset()) await ConfigSyncSampleData.SeedAsync(db, 1);
        var file = await ExportJsonAsync(fixture);
        await using (var db = Reset()) await ConfigSyncSampleData.SeedAsync(db, 2);
        var before = await DumpAsync(fixture);
        using var source = new CancellationTokenSource();
        source.Cancel();
        using var scope = fixture.CreateScope();

        await Should.ThrowAsync<OperationCanceledException>(() => Sync(scope).ImportAsync(
            new ConfigSyncImportRequestDto { Snapshot = JsonSerializer.Deserialize<StoreConfigSnapshotDto>(file, Web)!, DryRun = false }, source.Token));

        ConfigSyncSampleData.Diff(before, await DumpAsync(fixture)).ShouldBeEmpty();
        await using var check = fixture.CreateDbContext();
        (await check.AuditTrailEntries.SingleAsync(e => e.EntityType == "StoreConfiguration")).ActionDescription!.ShouldContain("failed");
    }

    /// <summary>
    /// Saving any setting on the test site writes the UCP values of its appsettings.json into the store row. They must not reach
    /// the live site, which has its own.
    /// </summary>
    [Fact]
    public async Task UcpValuesOfTheTestSitesAppSettings_DoNotReplaceThoseOfTheLiveSite()
    {
        await using (var db = Reset())
        {
            db.Add(new MerchelloStoreFactory().CreateStore("default", "Shop", "EUR", "DE", isDefault: true));
            await db.SaveChangesAsync();
            (await db.MerchelloStores.SingleAsync()).Ucp.AllowedAgents.ShouldBeNull();
        }

        // Test site: a person changes the phone number, nothing about UCP.
        using (var scope = fixture.CreateScope())
        {
            var settings = ActivatorUtilities.CreateInstance<MerchelloStoreSettingsService>(scope.ServiceProvider);
            var configuration = await settings.GetStoreConfigurationAsync();
            configuration.Store.Phone = "1";
            var saved = await settings.SaveStoreConfigurationAsync(configuration);
            saved.Success.ShouldBeTrue(string.Join(" ", saved.Messages.Select(m => m.Message)));
        }

        var file = await ExportJsonAsync(fixture);
        file.ShouldNotContain("allowedAgents", Case.Insensitive);

        // Live site: UCP comes from its own appsettings.json, for example AllowedAgents = [one agent].
        await using (var db = fixture.CreateDbContext())
        {
            var store = await db.MerchelloStores.SingleAsync();
            store.Ucp = new MerchelloStoreUcpSettings();
            await db.SaveChangesAsync();
        }

        Ok(await ImportAsync(fixture, file));

        await using var check = fixture.CreateDbContext();
        (await check.MerchelloStores.SingleAsync()).Ucp.AllowedAgents.ShouldBeNull("the live site must keep the AllowedAgents of its own appsettings.json");
    }

    /// <summary>Older files work: a setting that an older version did not export stays as it is on the target.</summary>
    [Theory]
    [InlineData("a setting inside a section")]
    [InlineData("a setting of an email")]
    public async Task SettingInsideASection_ThatAnOlderVersionDidNotExport_StaysAsItIs(string what)
    {
        await using (var db = Reset())
        {
            await ConfigSyncSampleData.SeedAsync(db, 1);
            (await db.MerchelloStores.SingleAsync()).Checkout.HideGiftCardInputWhenUnused = true;
            db.Entry(await db.MerchelloStores.SingleAsync()).Property(x => x.Checkout).IsModified = true;
            foreach (var e in await db.EmailConfigurations.ToListAsync()) { e.UseCustomCopy = true; e.HeadingExpression = "Hello"; }
            await db.SaveChangesAsync();
        }

        var file = JsonNode.Parse(await ExportJsonAsync(fixture))!;
        file["storeSettings"]!["checkout"]!.AsObject().Remove("hideGiftCardInputWhenUnused");
        foreach (var email in file["emailTemplates"]!.AsArray()) { email!.AsObject().Remove("useCustomCopy"); email.AsObject().Remove("headingExpression"); }

        Ok(await ImportAsync(fixture, file.ToJsonString()));

        await using var check = fixture.CreateDbContext();
        if (what == "a setting inside a section") (await check.MerchelloStores.SingleAsync()).Checkout.HideGiftCardInputWhenUnused.ShouldBeTrue();
        else (await check.EmailConfigurations.ToListAsync()).ShouldAllBe(e => e.UseCustomCopy && e.HeadingExpression == "Hello");
    }

    /// <summary>The text of the checkbox falls back to the same text. The country has its own test below.</summary>
    private static bool IsKnown(string line) => line.Contains("CheckboxText: <null>") || line.Contains("DefaultShippingCountry: <null>") || line.Contains("StoreCurrencyCode: <null>");

    private static bool IsLeftOut(string line) => IsKnown(line) || (line.StartsWith("store:") && LeftOut.Any(line.Contains)) || LeftOutEmail.Any(line.Contains);

    [Fact]
    public async Task DefaultCountry_ThatTheSourceDoesNotHave_DoesNotBecomeTheUnitedStates()
    {
        await using (var db = Reset())
        {
            var store = new MerchelloStoreFactory().CreateStore("default", "Shop", "GBP", "GB", isDefault: true);
            store.DefaultShippingCountry = null;
            db.Add(store);
            await db.SaveChangesAsync();
        }

        var file = await ExportJsonAsync(fixture);
        await using (var db = fixture.CreateDbContext())
        {
            (await db.MerchelloStores.SingleAsync()).DefaultShippingCountry = "GB";
            await db.SaveChangesAsync();
        }

        Ok(await ImportAsync(fixture, file));

        await using var check = fixture.CreateDbContext();
        (await check.MerchelloStores.SingleAsync()).DefaultShippingCountry.ShouldNotBe("US");
    }

    private MerchelloDbContext Reset()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        return fixture.CreateDbContext();
    }

    private IServiceScope StoreScope(Guid storeId)
    {
        var scope = fixture.CreateScope();
        scope.ServiceProvider.GetRequiredService<IStoreContext>().SetStore(storeId, "default", isDefaultStore: true);
        return scope;
    }

    private static StoreConfigSyncService Sync(IServiceScope scope) => ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider);

    private static async Task<SortedDictionary<string, string>> DumpAsync(ServiceTestFixture f)
    {
        await using var db = f.CreateDbContext();
        return await ConfigSyncSampleData.DumpAsync(db);
    }

    private static async Task<string> ExportJsonAsync(ServiceTestFixture f)
    {
        using var scope = f.CreateScope();
        return JsonSerializer.Serialize(await Sync(scope).ExportAsync(), Web);
    }

    private static async Task<CrudResult<ConfigSyncDiffResultDto>> ImportAsync(ServiceTestFixture f, string json, bool dryRun = false)
    {
        using var scope = f.CreateScope();
        return await Sync(scope).ImportAsync(new ConfigSyncImportRequestDto { Snapshot = JsonSerializer.Deserialize<StoreConfigSnapshotDto>(json, Web)!, DryRun = dryRun });
    }

    private static T Ok<T>(CrudResult<T> result)
    {
        result.Success.ShouldBeTrue(string.Join(" ", result.Messages.Select(m => m.Message)));
        return result.ResultObject!;
    }

    private static string Hash(string json)
    {
        var node = JsonNode.Parse(json)!;
        // A new store needs a currency, so it gets USD when the source has none.
        node["storeSettings"]!["storeCurrencyCode"] ??= "USD";
        return ConfigSyncContentHash.Compute(JsonSerializer.SerializeToElement(node));
    }

    private static void Collect(JsonNode node, List<string> paths)
    {
        if (node is JsonObject o) foreach (var (key, value) in o) { paths.Add(value?.GetPath() ?? $"{o.GetPath()}.{key}"); if (value != null) Collect(value, paths); }
        else if (node is JsonArray a) foreach (var item in a.Take(2)) { paths.Add(item!.GetPath()); Collect(item, paths); }
    }

    private static bool Replace(JsonNode root, string path, string mode)
    {
        var node = root;
        var parts = System.Text.RegularExpressions.Regex.Matches(path, @"\.(\w+)|\[(\d+)\]").ToList();
        for (var i = 0; i < parts.Count; i++)
        {
            var key = parts[i].Groups[1].Value;
            var last = i == parts.Count - 1;
            if (key.Length > 0)
            {
                if (last)
                {
                    if (mode == "blank" && node[key]?.GetValueKind() != JsonValueKind.String) return false;
                    node[key] = mode == "null" ? null : " ";
                    return true;
                }

                node = node[key]!;
            }
            else
            {
                var index = int.Parse(parts[i].Groups[2].Value, CultureInfo.InvariantCulture);
                if (last)
                {
                    if (mode == "blank") return false;
                    node.AsArray()[index] = null;
                    return true;
                }

                node = node[index]!;
            }
        }

        return false;
    }
}
