using System.Diagnostics;
using System.Text.Json;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Settings.Factories;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.ConfigSync;

[Collection("Integration Tests")]
public class ConfigSyncLargeImportTests(ServiceTestFixture fixture, ITestOutputHelper output) : IClassFixture<ServiceTestFixture>
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task LargeImport_IsFast_AndIsInTheAuditTrail()
    {
        // About a second for 3,300 rows. A query per row made it a minute.
        const int ratesPerGroup = 300;
        fixture.ResetDatabase();
        await using (var db = fixture.CreateDbContext())
        {
            db.Add(new MerchelloStoreFactory().CreateStore("default", "Shop", "EUR", "DE", isDefault: true));
            await db.SaveChangesAsync();
        }

        var file = new StoreConfigSnapshotDto { StoreSettings = null };
        for (var g = 0; g < 10; g++)
        {
            file.TaxGroups.Add(new ConfigSyncTaxGroupDto
            {
                Id = Guid.NewGuid(), Name = $"T{g}", TaxPercentage = 1,
                Rates = Enumerable.Range(0, ratesPerGroup).Select(r => new ConfigSyncTaxGroupRateDto { Id = Guid.NewGuid(), CountryCode = "US", RegionCode = $"R{r}", TaxPercentage = 2 }).ToList()
            });
        }

        file.ReturnReasons = Enumerable.Range(0, ratesPerGroup).Select(i => new ConfigSyncReturnReasonDto { Name = $"Reason {i}" }).ToList();
        using var scope = fixture.CreateScope();
        var watch = Stopwatch.StartNew();
        (await ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider).ImportAsync(new ConfigSyncImportRequestDto { Snapshot = file, DryRun = false })).Success.ShouldBeTrue();
        var elapsed = watch.Elapsed;
        await using var check = fixture.CreateDbContext();
        var entry = await check.AuditTrailEntries.SingleAsync(e => e.EntityType == "StoreConfiguration");
        entry.ActionDescription!.ShouldContain($"{10 + ratesPerGroup} created");
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15), "Other saves wait for the import, and give up after 25 seconds.");
    }

    [Theory]
    [InlineData(500)]
    [InlineData(2000)]
    public async Task EveryList_IsFast(int count)
    {
        fixture.ResetDatabase();
        await using (var db = fixture.CreateDbContext())
        {
            db.Add(new MerchelloStoreFactory().CreateStore("default", "Shop", "EUR", "DE", isDefault: true));
            await db.SaveChangesAsync();
        }

        var file = Big(count, "x");
        await Time("create", file);
        await Time("unchanged", file);
        file = Big(count, "y");
        var elapsed = await Time("update", file);
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(25));

        async Task<TimeSpan> Time(string what, StoreConfigSnapshotDto snapshot)
        {
            var json = JsonSerializer.Serialize(snapshot, Web);
            var watch = Stopwatch.StartNew();
            var r = await ImportAsync(json);
            output.WriteLine($"{count} {what}: {watch.Elapsed}");
            (what switch { "create" => r.CreateCount, "update" => r.UpdateCount, _ => r.UnchangedCount }).ShouldBe(count * 6);
            return watch.Elapsed;
        }
    }

    private static StoreConfigSnapshotDto Big(int count, string text)
    {
        var file = new StoreConfigSnapshotDto { StoreSettings = null };
        for (var i = 0; i < count; i++)
        {
            file.TaxGroups.Add(new() { Id = ConfigSyncSampleData.Id($"t{i}"), Name = $"T{i}", TaxPercentage = text.Length + (text == "y" ? 1 : 0), Rates = [new() { Id = ConfigSyncSampleData.Id($"r{i}"), CountryCode = "FR", TaxPercentage = 3 }] });
            file.Markets.Add(new() { Id = ConfigSyncSampleData.Id($"m{i}"), Name = $"M{i} {text}", Alias = $"m{i}", CurrencyCode = "EUR", CountryCodes = ["FR", "DE"] });
            file.CustomOrderStatuses.Add(new() { Id = ConfigSyncSampleData.Id($"s{i}"), Name = $"S{i} {text}", Alias = $"s{i}" });
            file.ReturnReasons.Add(new() { Id = ConfigSyncSampleData.Id($"rr{i}"), Name = $"R{i}", Description = text });
            file.DocumentTemplates.Add(new() { Id = ConfigSyncSampleData.Id($"d{i}"), Name = $"D{i} {text}", Alias = $"d{i}", TemplateType = "Print", OutputFormat = "Html", ViewPath = "~/Views/Merchello/Print/A.cshtml" });
            file.EmailTemplates.Add(new() { Id = ConfigSyncSampleData.Id($"e{i}"), Name = $"E{i}", Topic = "order.created", TemplatePath = "Order.cshtml", SubjectExpression = text });
        }

        return file;
    }

    private async Task<ConfigSyncDiffResultDto> ImportAsync(string json)
    {
        using var scope = fixture.CreateScope();
        var result = await ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider)
            .ImportAsync(new ConfigSyncImportRequestDto { Snapshot = JsonSerializer.Deserialize<StoreConfigSnapshotDto>(json, Web)!, DryRun = false });
        result.Success.ShouldBeTrue(string.Join(" ", result.Messages.Select(m => m.Message)));
        return result.ResultObject!;
    }
}
