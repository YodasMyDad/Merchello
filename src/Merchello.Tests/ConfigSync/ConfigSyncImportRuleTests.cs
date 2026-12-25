using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Models;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Data;
using Merchello.Core.Markets.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.TaxGroup;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.ConfigSync;

/// <summary>An import follows the rules of a change by hand, and says what a person has to know.</summary>
[Collection("Integration Tests")]
public class ConfigSyncImportRuleTests : IClassFixture<ServiceTestFixture>
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly ServiceTestFixture _fixture;
    private readonly Mock<IMerchelloNotificationPublisher> _publisher = new();
    private readonly MerchelloStore _store = new MerchelloStoreFactory().CreateStore("default", "Shop", "EUR", "DE", isDefault: true);

    public ConfigSyncImportRuleTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SimpleMode_IsRefusedWhileTheStoreHasSeveralWarehouses_AlsoInAPreview(bool dryRun)
    {
        _store.StoreMode = StoreMode.Advanced;
        await AddAsync(_store, new Warehouse { Name = "One" }, new Warehouse { Name = "Two" });
        var file = await ExportAsync();
        file.StoreSettings!.StoreMode = nameof(StoreMode.Simple);

        var result = await ImportAsync(file, dryRun);

        result.Success.ShouldBeFalse();
        result.Messages.ShouldHaveSingleItem().Message!.ShouldContain("Cannot switch to Simple Mode while 2 warehouses exist");
    }

    [Theory]
    [InlineData(StoreMode.Simple, "The store has this mode already, so nothing changes.")]
    [InlineData(StoreMode.Advanced, "The store may use only one of the warehouses.")]
    public async Task SimpleMode_IsAcceptedWhenTheRuleAllowsIt(StoreMode currentMode, string reason)
    {
        var usable = new Warehouse { Name = "One" };
        _store.StoreMode = currentMode;
        _store.RestrictWarehousesToAssigned = currentMode == StoreMode.Advanced;
        await AddAsync(_store, usable, new Warehouse { Name = "Two" }, new MerchelloStoreWarehouse { StoreId = _store.Id, WarehouseId = usable.Id });
        var file = await ExportAsync();
        file.StoreSettings!.StoreMode = nameof(StoreMode.Simple);

        (await ImportAsync(file)).Success.ShouldBeTrue(reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SimpleMode_CountsOnlyTheWarehousesOfTheStore_ByHandAndInAnImport(bool byHand)
    {
        var warehouses = Enumerable.Range(0, 3).Select(i => new Warehouse { Name = $"W{i}" }).ToArray();
        await AddAsync([_store, .. warehouses]);
        await using (var db = _fixture.CreateDbContext())
        {
            var store = await db.MerchelloStores.SingleAsync();
            store.StoreMode = StoreMode.Advanced;
            store.RestrictWarehousesToAssigned = true;
            db.AddRange(warehouses.Take(2).Select(w => new MerchelloStoreWarehouse { StoreId = _store.Id, WarehouseId = w.Id }));
            await db.SaveChangesAsync();
        }

        (await SwitchAsync()).ShouldBe("Cannot switch to Simple Mode while 2 warehouses exist. Consolidate to a single warehouse first.");
        await using (var db = _fixture.CreateDbContext())
        {
            db.Remove(await db.MerchelloStoreWarehouses.FirstAsync());
            await db.SaveChangesAsync();
        }

        (await SwitchAsync()).ShouldBeEmpty();

        async Task<string> SwitchAsync()
        {
            using var scope = _fixture.CreateScope();
            if (byHand)
            {
                var r = await ActivatorUtilities.CreateInstance<MerchelloStoreSettingsService>(scope.ServiceProvider).SwitchStoreModeAsync(StoreMode.Simple);
                return string.Join(" ", r.Messages.Select(m => m.Message));
            }

            return string.Join(" ", (await ImportAsync(JsonSerializer.Deserialize<StoreConfigSnapshotDto>("""{"storeKey":"default","storeSettings":{"storeKey":"default","storeMode":"Simple"}}""", Web)!)).Messages.Select(m => m.Message));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SimpleMode_LinksProductsWithoutAWarehouse_ByHandAndInAnImport(bool byHand)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Only");
        var unlinked = data.CreateProduct("Unlinked");
        var digital = data.CreateProduct("Download");
        digital.ProductRoot.IsDigitalProduct = true;
        await data.SaveChangesAsync();
        _store.StoreMode = StoreMode.Advanced;
        await AddAsync(_store);
        var file = JsonSerializer.Deserialize<StoreConfigSnapshotDto>("""{"storeKey":"default","storeSettings":{"storeKey":"default","storeMode":"Simple"}}""", Web)!;
        if (byHand)
        {
            using var scope = _fixture.CreateScope();
            (await ActivatorUtilities.CreateInstance<MerchelloStoreSettingsService>(scope.ServiceProvider).SwitchStoreModeAsync(StoreMode.Simple)).Success.ShouldBeTrue();
        }
        else
        {
            var preview = await ImportAsync(file, dryRun: true);
            preview.ResultObject!.Warnings.ShouldHaveSingleItem().ShouldContain("1 product(s) without a warehouse");
            await using (var before = _fixture.CreateDbContext())
            {
                (await before.ProductRootWarehouses.CountAsync()).ShouldBe(0, "A preview changes nothing.");
            }

            (await ImportAsync(file)).Success.ShouldBeTrue();
        }

        await using var db = _fixture.CreateDbContext();
        (await db.ProductRootWarehouses.SingleAsync()).ProductRootId.ShouldBe(unlinked.ProductRootId);
        var row = await db.ProductWarehouses.SingleAsync();
        row.ProductId.ShouldBe(unlinked.Id);
        row.WarehouseId.ShouldBe(warehouse.Id);
        (await db.MerchelloStores.SingleAsync()).DefaultWarehouseId.ShouldBe(warehouse.Id);
    }

    /// <summary>uSync and Deploy log the warnings themselves.</summary>
    [Theory]
    [InlineData(null, 1)]
    [InlineData(ConfigSyncImportSources.USync, 0)]
    [InlineData(ConfigSyncImportSources.Deploy, 0)]
    public async Task Warnings_AreLoggedOnceByTheImport_AndNotByThePreview(string? source, int times)
    {
        await AddAsync(new Warehouse { Name = "One" }, new Warehouse { Name = "Two" });
        var request = new ConfigSyncImportRequestDto
        {
            Snapshot = new StoreConfigSnapshotDto { StoreSettings = new StoreConfigSettingsSnapshotDto { StoreCurrencyCode = "EUR" } },
            Context = new ConfigSyncImportContext { Source = source }
        };
        var logger = new Mock<ILogger<StoreConfigSyncService>>();
        using var scope = _fixture.CreateScope();
        var service = ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider, logger.Object);

        (await service.PreviewDiffAsync(request)).Warnings.ShouldHaveSingleItem();
        logger.Invocations.Where(i => i.Method.Name == nameof(ILogger.Log)).ShouldBeEmpty();
        request.DryRun = false;
        (await service.ImportAsync(request)).ResultObject!.Warnings.ShouldHaveSingleItem();
        logger.Invocations.Count(i => i.Method.Name == nameof(ILogger.Log) && $"{i.Arguments[2]}".Contains("2 warehouses")).ShouldBe(times);
    }

    [Fact]
    public async Task ChangedTaxGroups_AreAnnouncedAfterTheCommit_LikeAChangeByHand()
    {
        var renamed = new TaxGroup { Name = "Old", TaxPercentage = 20m };
        await AddAsync(_store, renamed, new TaxGroup { Name = "Same", TaxPercentage = 5m });
        var file = await ExportAsync();
        file.TaxGroups.Single(g => g.Id == renamed.Id).Name = "New";
        file.TaxGroups.Add(new ConfigSyncTaxGroupDto { Name = "Added", TaxPercentage = 7m });
        var announced = new List<string>();
        _publisher.Setup(x => x.PublishAsync(It.IsAny<TaxGroupSavedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async (TaxGroupSavedNotification x, CancellationToken _) => announced.Add($"saved {await GetSavedNameAsync(x.TaxGroup.Id)}"));
        _publisher.Setup(x => x.PublishAsync(It.IsAny<TaxGroupCreatedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async (TaxGroupCreatedNotification x, CancellationToken _) =>
            {
                announced.Add($"created {await GetSavedNameAsync(x.TaxGroup.Id)}");
                throw new InvalidOperationException("A handler that fails must not fail the import.");
            });

        await ImportAsync(file, dryRun: true);
        announced.ShouldBeEmpty();

        (await ImportAsync(file)).Success.ShouldBeTrue();
        announced.Order().ShouldBe(["created Added", "saved New"]);

        announced.Clear();
        (await ImportAsync(await ExportAsync())).Success.ShouldBeTrue();
        announced.ShouldBeEmpty();
    }

    [Fact]
    public async Task Announcements_SurviveHandlersThatWriteThrowAndCancel()
    {
        var groups = Enumerable.Range(0, 300).Select(i => new TaxGroup { Name = $"T{i}", TaxPercentage = 1 }).ToArray();
        await AddAsync([_store, .. groups]);
        var file = JsonSerializer.SerializeToNode(await ExportAsync(), Web)!;
        var items = file["taxGroups"]!.AsArray();
        for (var i = 0; i < 150; i++) items[i]!["taxPercentage"] = 2;
        items[200]!["rates"] = new JsonArray(new JsonObject { ["countryCode"] = "FR", ["taxPercentage"] = 5 });
        using var cancel = new CancellationTokenSource();
        var heard = new List<Guid>();
        _publisher.Setup(x => x.PublishAsync(It.IsAny<TaxGroupSavedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async (TaxGroupSavedNotification x, CancellationToken token) =>
            {
                cancel.Cancel();
                token.IsCancellationRequested.ShouldBeFalse();
                heard.Add(x.TaxGroup.Id);
                await using var db = _fixture.CreateDbContext();
                var row = await db.TaxGroups.SingleAsync(g => g.Id == x.TaxGroup.Id);
                row.TaxPercentage.ShouldBe(2);
                row.DateUpdated = DateTime.UtcNow;
                await db.SaveChangesAsync();
                if (heard.Count % 2 == 0) throw new OperationCanceledException();
            });

        // Failed import: nothing is announced.
        var bad = file.DeepClone();
        bad["taxGroups"]![299]!["taxPercentage"] = 101;
        (await ImportAsync(Read(bad))).Success.ShouldBeFalse();
        (await ImportAsync(Read(file), dryRun: true)).Success.ShouldBeTrue();
        heard.ShouldBeEmpty();

        using var scope = _fixture.CreateScope();
        (await CreateService(scope).ImportAsync(new ConfigSyncImportRequestDto { Snapshot = Read(file), DryRun = false }, cancel.Token)).Success.ShouldBeTrue();

        heard.Count.ShouldBe(150);
        heard.Distinct().Count().ShouldBe(150);
        await using var check = _fixture.CreateDbContext();
        (await check.AuditTrailEntries.CountAsync(e => e.EntityType == "StoreConfiguration")).ShouldBe(2);

        static StoreConfigSnapshotDto Read(JsonNode json) => json.Deserialize<StoreConfigSnapshotDto>(Web)!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InactiveDefaultMarket_GivesAWarning(bool dryRun)
    {
        await AddAsync(_store, new Market { StoreId = _store.Id, Name = "Europe", Alias = "eu", CurrencyCode = "EUR", IsDefault = true });
        var file = await ExportAsync();
        (await ImportAsync(file, dryRun)).ResultObject!.Warnings.ShouldBeEmpty();

        file.Markets.Single().IsActive = false;

        (await ImportAsync(file, dryRun)).ResultObject!.Warnings.ShouldHaveSingleItem()
            .ShouldContain("The default market 'Europe' is not active");
    }

    [Fact]
    public async Task MarketThatThePersonMayNotSee_IsReportedWithoutItsValues()
    {
        await AddAsync(_store, new Market { StoreId = _store.Id, Name = "Europe", Alias = "eu", CurrencyCode = "EUR", PercentageAdjustment = 12.5m });
        var file = await ExportAsync();
        file.Markets.Single().PriceAdjustmentPercent = 0;

        var hidden = await ImportAsync(file, dryRun: true, new ConfigSyncImportContext { CanSeeMarkets = false });
        var visible = await ImportAsync(file, dryRun: true);

        hidden.ResultObject!.Items.Single(i => i.EntityType == "Market").Summary!.ShouldNotContain("12.5");
        visible.ResultObject!.Items.Single(i => i.EntityType == "Market").Summary!.ShouldContain("12.5");
    }

    [Fact]
    public async Task FileThatIsNotComplete_GivesAWarning_AndLeavesTheRestAlone()
    {
        await AddAsync(_store, new Market { StoreId = _store.Id, Name = "Europe", Alias = "eu", CurrencyCode = "EUR" });
        var file = await ExportAsync();
        file.Markets = [];
        file.LeftOut = ["markets"];

        (await ImportAsync(file)).ResultObject!.Warnings.ShouldHaveSingleItem().ShouldContain("markets");

        await using var db = _fixture.CreateDbContext();
        (await db.Markets.CountAsync()).ShouldBe(1);
    }

    /// <summary>The Backoffice refuses these values today, but older versions and SQLite accepted them.</summary>
    [Fact]
    public async Task OwnExportWithOldDataThatIsNotValidToday_StillImports()
    {
        _store.Checkout.PrimaryColor = "blue";
        await AddAsync(
            _store,
            new Market { StoreId = _store.Id, Name = "Europe", Alias = "eu", CurrencyCode = "€" },
            new DocumentTemplate { StoreId = _store.Id, Name = "Slip", Alias = "packing slip" });
        var file = await ExportAsync();

        var result = await ImportAsync(file);
        result.Success.ShouldBeTrue(string.Join(" ", result.Messages.Select(m => m.Message)));
        result.ResultObject!.Items.ShouldAllBe(i => i.ChangeType == "Unchanged");

        file.Markets.Single().Name = "EU";
        (await ImportAsync(file)).Success.ShouldBeTrue("the currency does not change");
        file.Markets.Single().CurrencyCode = "$";
        (await ImportAsync(file)).Success.ShouldBeFalse("a setting that changes must be valid");
    }

    [Fact]
    public async Task AliasThatIsInTheFileTwice_IsRefusedWhenTheTargetDoesNotHaveBothRows()
    {
        await AddAsync(_store);
        var file = await ExportAsync();
        file.Markets =
        [
            new ConfigSyncMarketDto { Id = Guid.NewGuid(), Name = "One", Alias = "eu", CurrencyCode = "EUR" },
            new ConfigSyncMarketDto { Id = Guid.NewGuid(), Name = "Two", Alias = "eu", CurrencyCode = "EUR" }
        ];

        (await ImportAsync(file)).Messages.ShouldHaveSingleItem().Message!.ShouldContain("'eu' is in the file more than once");
    }

    private async Task<string?> GetSavedNameAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.TaxGroups.SingleAsync(g => g.Id == id)).Name;
    }

    private async Task AddAsync(params object[] entities)
    {
        await using var db = _fixture.CreateDbContext();
        db.AddRange(entities);
        await db.SaveChangesAsync();
    }

    /// <summary>Goes through JSON, as every real file does.</summary>
    private async Task<StoreConfigSnapshotDto> ExportAsync()
    {
        using var scope = _fixture.CreateScope();
        return JsonSerializer.Deserialize<StoreConfigSnapshotDto>(JsonSerializer.Serialize(await CreateService(scope).ExportAsync()))!;
    }

    private async Task<CrudResult<ConfigSyncDiffResultDto>> ImportAsync(
        StoreConfigSnapshotDto file,
        bool dryRun = false,
        ConfigSyncImportContext? context = null)
    {
        using var scope = _fixture.CreateScope();
        return await CreateService(scope).ImportAsync(new ConfigSyncImportRequestDto { Snapshot = file, DryRun = dryRun, Context = context });
    }

    private StoreConfigSyncService CreateService(IServiceScope scope) =>
        ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider, _publisher.Object);
}
