using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Auditing.Services.Parameters;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Models;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Markets.Models;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.ConfigSync;

/// <summary>What an import may change, and the trace that it leaves.</summary>
[Collection("Integration Tests")]
public class ConfigSyncImportAuditTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloStore _store = new MerchelloStoreFactory().CreateStore("uk", "UK shop", "GBP", "GB", isDefault: true);

    public ConfigSyncImportAuditTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        var db = _fixture.DbContext;
        db.MerchelloStores.Add(_store);
        db.TaxGroups.Add(new TaxGroup { Name = "Standard", TaxPercentage = 20m });
        db.Markets.Add(new Market { StoreId = _store.Id, Name = "Home", Alias = "home", CurrencyCode = "GBP" });
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData(null, "System")]
    [InlineData(ConfigSyncImportSources.USync, "uSync")]
    [InlineData(ConfigSyncImportSources.Deploy, "Deploy")]
    public async Task Import_WritesOneEntryWithSourceStoreAndChanges(string? source, string expectedSource)
    {
        var snapshot = await ExportAsync();
        snapshot.TaxGroups.Single().TaxPercentage = 17.5m;
        snapshot.StoreSettings!.Policies!.TermsContent = new string('x', 5000);
        snapshot.ReturnReasons.Add(new ConfigSyncReturnReasonDto { Name = "Broken" });

        (await ImportAsync(snapshot, new ConfigSyncImportContext { Source = source })).Success.ShouldBeTrue();

        var entry = await GetSingleEntryAsync();
        entry.Source.ShouldBe(expectedSource);
        entry.StoreId.ShouldBe(_store.Id);
        entry.EntityId.ShouldBe(_store.Id);
        entry.EntityReference.ShouldBe("uk");
        entry.Action.ShouldBe(AuditAction.Updated);
        entry.ActionDescription.ShouldBe("Configuration import succeeded: 1 created, 2 updated, 1 unchanged.");
        JsonSerializer.Deserialize<List<FieldChange>>(entry.ChangesJson!, JsonSerializerOptions.Web).ShouldBe(
        [
            new FieldChange("Store 'UK shop': policies.termsContent", null, "(text of 5000 characters)"),
            new FieldChange("Tax group 'Standard': taxPercentage", "20", "17.5"),
            new FieldChange("Return reason 'Broken'", null, "Created")
        ]);
    }

    [Fact]
    public async Task Import_ThatFails_WritesOneEntryWithTheReason()
    {
        var snapshot = await ExportAsync();
        snapshot.TaxGroups.Single().TaxPercentage = 170m;

        (await ImportAsync(snapshot)).Success.ShouldBeFalse();

        var entry = await GetSingleEntryAsync();
        entry.ActionDescription!.ShouldStartWith("Configuration import failed, nothing was changed: Invalid tax percentage");
        entry.ChangesJson.ShouldBeNullOrEmpty();
    }

    [Fact]
    public async Task Import_ThatChangesNothing_WritesOneEntry_AndAPreviewNone()
    {
        var snapshot = await ExportAsync();
        using (var scope = _fixture.CreateScope())
        {
            await CreateService(scope).PreviewDiffAsync(new ConfigSyncImportRequestDto { Snapshot = snapshot });
        }

        (await ImportAsync(snapshot)).Success.ShouldBeTrue();

        (await GetSingleEntryAsync()).ActionDescription.ShouldBe("Configuration import succeeded: 0 created, 0 updated, 3 unchanged.");
    }

    [Fact]
    public async Task Import_SucceedsWhenTheAuditEntryCannotBeWritten()
    {
        var snapshot = await ExportAsync();
        snapshot.TaxGroups.Single().TaxPercentage = 17.5m;
        var audit = new Mock<IAuditTrailService>();
        audit.Setup(x => x.LogAsync(It.IsAny<LogAuditEntryParameters>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException());
        using var scope = _fixture.CreateScope();

        var result = await ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider, audit.Object)
            .ImportAsync(new ConfigSyncImportRequestDto { Snapshot = snapshot, DryRun = false });

        result.Success.ShouldBeTrue();
        audit.Invocations.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Import_WhoseCallerGoesAwayAfterTheCommit_StillRefreshesTheCachesAndWritesTheEntry()
    {
        var snapshot = await ExportAsync();
        snapshot.StoreSettings!.LowStockThreshold = 9;
        using var cancellation = new CancellationTokenSource();
        var cleared = new List<string>();
        var cache = new Mock<ICacheService>();
        cache.Setup(x => x.RemoveByTagAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string tag, CancellationToken ct) =>
            {
                cancellation.Cancel();
                ct.ThrowIfCancellationRequested();
                cleared.Add(tag);
                return Task.CompletedTask;
            });
        using var scope = _fixture.CreateScope();

        await ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider, cache.Object)
            .ImportAsync(new ConfigSyncImportRequestDto { Snapshot = snapshot, DryRun = false }, cancellation.Token);

        cleared.ShouldContain(Core.Constants.CacheTags.StoreSettings);
        cleared.ShouldContain(Core.Constants.CacheTags.Markets);
        cleared.ShouldContain(Core.Constants.CacheTags.Tax);
        (await GetSingleEntryAsync()).Action.ShouldBe(AuditAction.Updated);
    }

    [Theory]
    [InlineData("market")]
    [InlineData("tax group")]
    [InlineData("checkout script")]
    [InlineData("setting")]
    public async Task Import_NeedsTheRightForWhatItChanges_AndAPreviewNamesIt(string change)
    {
        var context = new ConfigSyncImportContext
        {
            CanChangeMarkets = change != "market",
            CanChangeTaxGroups = change != "tax group",
            CanChangeAdministratorSettings = change != "checkout script",
            CanChangeSettings = change != "setting"
        };
        var snapshot = await ExportAsync();
        (await ImportAsync(snapshot, context)).Success.ShouldBeTrue("an unchanged file changes nothing that needs a right");
        switch (change)
        {
            case "market": snapshot.Markets.Single().SortOrder = 3; break;
            case "tax group": snapshot.TaxGroups.Single().TaxPercentage = 5m; break;
            case "checkout script": snapshot.StoreSettings!.Checkout!.CustomScriptUrl = "/js/own.js"; break;
            default: snapshot.StoreSettings!.LowStockThreshold = 9; break;
        }

        using (var scope = _fixture.CreateScope())
        {
            var preview = await CreateService(scope).ImportAsync(new ConfigSyncImportRequestDto { Snapshot = snapshot, Context = context });
            preview.Success.ShouldBeTrue();
            preview.ResultObject!.Warnings.Count.ShouldBe(1);
            preview.ResultObject.UpdateCount.ShouldBe(1);
        }

        var refused = await ImportAsync(snapshot, context);
        refused.Success.ShouldBeFalse();
        refused.Messages.Single().ShouldBeOfType<ConfigSyncPermissionMessage>();
        (await ImportAsync(snapshot)).ResultObject!.UpdateCount.ShouldBe(1, "the refused import must not have saved anything");
    }

    [Fact]
    public async Task Preview_WhileAllStoresIsSelected_GivesTheErrorOfTheImport()
    {
        var snapshot = await ExportAsync();
        using var scope = _fixture.CreateScope();
        using var allStores = scope.ServiceProvider.GetRequiredService<IStoreContext>().BeginAllStoresScope();

        var preview = await CreateService(scope).ImportAsync(new ConfigSyncImportRequestDto { Snapshot = snapshot });

        preview.Messages.Single().Message!.ShouldContain("Select a specific store first");
    }

    private async Task<AuditTrailEntry> GetSingleEntryAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.AuditTrailEntries.SingleAsync(e => e.EntityType == "StoreConfiguration");
    }

    private async Task<StoreConfigSnapshotDto> ExportAsync()
    {
        using var scope = _fixture.CreateScope();
        return await CreateService(scope).ExportAsync();
    }

    private async Task<Core.Shared.Models.CrudResult<ConfigSyncDiffResultDto>> ImportAsync(
        StoreConfigSnapshotDto snapshot,
        ConfigSyncImportContext? context = null)
    {
        using var scope = _fixture.CreateScope();
        return await CreateService(scope).ImportAsync(new ConfigSyncImportRequestDto { Snapshot = snapshot, DryRun = false, Context = context });
    }

    private static StoreConfigSyncService CreateService(IServiceScope scope) =>
        ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider);
}
