using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Markets;

/// <summary>
/// A store has at most one default market. When an older version left two, the one that checkout uses stays, so that prices
/// do not change.
/// </summary>
[Collection("Integration Tests")]
public class DefaultMarketTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloStore _store = new MerchelloStoreFactory().CreateStore("default", "Shop", "EUR", "DE", isDefault: true);
    private readonly MerchelloStore _otherStore = new MerchelloStoreFactory().CreateStore("other", "Other", "EUR", "DE");

    public DefaultMarketTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        var db = _fixture.DbContext;
        db.MerchelloStores.AddRange(_store, _otherStore);
        db.Markets.Add(new Market { StoreId = _otherStore.Id, Name = "Other", Alias = "other", IsDefault = true });
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Import_WithANewDefault_TakesTheDefaultFromTheOldOne_AlsoWhenThatIsNotInTheFile()
    {
        await AddAsync("Old", isDefault: true);
        await AddAsync("Shared", isDefault: true, storeId: null);
        var snapshot = await ExportAsync();
        snapshot.Markets = [new ConfigSyncMarketDto { Alias = "new", Name = "New", CurrencyCode = "EUR", IsDefault = true }];

        var result = await ImportAsync(snapshot);

        (await GetDefaultsAsync()).ShouldBe(["New"]);
        result.Items.Where(i => i.EntityType == "Market").Select(i => $"{i.ChangeType} {i.EntityKey} {i.Summary}").Order().ShouldBe(
            ["Create new EUR (0 countries)", "Update old isDefault: true → false", "Update shared isDefault: true → false"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_RepairsAStoreWithTwoDefaults_AndKeepsTheOneThatCheckoutUses(bool fileHasBoth)
    {
        await AddAsync("A", isDefault: true, isActive: false);
        await AddAsync("B", isDefault: true, sortOrder: 2);
        await AddAsync("C", isDefault: true, sortOrder: 1);
        await AddAsync("D", isDefault: false);
        var used = await GetCheckoutDefaultAsync();
        var snapshot = await ExportAsync();
        if (!fileHasBoth)
        {
            snapshot.Markets.RemoveAll(m => m.IsDefault);
        }

        var result = await ImportAsync(snapshot);

        used.ShouldBe("C");
        (await GetDefaultsAsync()).ShouldBe(["C"]);
        result.Warnings.ShouldContain(w => w.Contains("only 'C' is kept as the default"));
        (await ImportAsync(snapshot)).UpdateCount.ShouldBe(0);
        (await GetDefaultsAsync()).ShouldBe(["C"]);
    }

    [Theory]
    [InlineData("save a market that is not the default", "C")]
    [InlineData("save the default that checkout does not use", "C")]
    [InlineData("save the default that checkout uses", "C")]
    [InlineData("make another market the default", "D")]
    [InlineData("clear the default that checkout uses", "B")]
    [InlineData("add a market", "C")]
    [InlineData("add a default market", "New")]
    public async Task Save_RepairsAStoreWithTwoDefaults(string action, string expected)
    {
        await AddAsync("B", isDefault: true, sortOrder: 2);
        await AddAsync("C", isDefault: true, sortOrder: 1, storeId: null);
        await AddAsync("D", isDefault: false);
        using (var scope = CreateScope())
        {
            var markets = scope.ServiceProvider.GetRequiredService<IMarketService>();
            var result = action switch
            {
                "save a market that is not the default" => await SaveAsync(markets, "D", isDefault: false),
                "save the default that checkout does not use" => await SaveAsync(markets, "B", isDefault: true),
                "save the default that checkout uses" => await SaveAsync(markets, "C", isDefault: true),
                "make another market the default" => await SaveAsync(markets, "D", isDefault: true),
                "clear the default that checkout uses" => await SaveAsync(markets, "C", isDefault: false),
                "add a market" => await markets.CreateMarketAsync(new CreateMarketDto { Name = "New", CurrencyCode = "EUR" }),
                _ => await markets.CreateMarketAsync(new CreateMarketDto { Name = "New", CurrencyCode = "EUR", IsDefault = true })
            };
            result.Success.ShouldBeTrue(string.Join(" ", result.Messages.Select(m => m.Message)));
        }

        (await GetDefaultsAsync()).ShouldBe([expected]);
        (await GetCheckoutDefaultAsync()).ShouldBe(expected);
    }

    [Fact]
    public async Task ImportsAndSavesAtTheSameTime_LeaveOneDefault()
    {
        var snapshot = await ExportAsync();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            if (i % 2 == 0)
            {
                await ImportAsync(new StoreConfigSnapshotDto
                {
                    StoreKey = snapshot.StoreKey,
                    StoreSettings = null,
                    Markets = [new ConfigSyncMarketDto { Alias = $"m{i}", Name = $"M{i}", CurrencyCode = "EUR", IsDefault = true }]
                });
            }
            else
            {
                using var scope = CreateScope();
                (await scope.ServiceProvider.GetRequiredService<IMarketService>().CreateMarketAsync(
                    new CreateMarketDto { Name = $"M{i}", CurrencyCode = "EUR", IsDefault = true })).Success.ShouldBeTrue();
            }
        })));

        (await GetDefaultsAsync()).Count.ShouldBe(1);
        await using var db = _fixture.CreateDbContext();
        (await db.Markets.CountAsync(m => m.StoreId != _otherStore.Id)).ShouldBe(8);
        (await db.Markets.SingleAsync(m => m.StoreId == _otherStore.Id)).IsDefault.ShouldBeTrue("another store has its own default");
    }

    /// <summary>A request for the store. Without one, only markets without a store are visible.</summary>
    private IServiceScope CreateScope()
    {
        var scope = _fixture.CreateScope();
        scope.ServiceProvider.GetRequiredService<IStoreContext>().SetStore(_store.Id, _store.StoreKey, isDefaultStore: true);
        return scope;
    }

    private async Task<Core.Shared.Models.CrudResult<Market>> SaveAsync(IMarketService markets, string name, bool isDefault)
    {
        await using var db = _fixture.CreateDbContext();
        var market = await db.Markets.SingleAsync(m => m.Name == name);
        return await markets.UpdateMarketAsync(market.Id, new UpdateMarketDto
        {
            Name = name, CurrencyCode = "EUR", IsDefault = isDefault, IsActive = true, SortOrder = market.SortOrder
        });
    }

    private Task AddAsync(string name, bool isDefault, bool isActive = true, int sortOrder = 0) =>
        AddAsync(name, isDefault, _store.Id, isActive, sortOrder);

    private async Task AddAsync(string name, bool isDefault, Guid? storeId, bool isActive = true, int sortOrder = 0)
    {
        await using var db = _fixture.CreateDbContext();
        db.Markets.Add(new Market
        {
            StoreId = storeId, Name = name, Alias = name.ToLowerInvariant(), IsDefault = isDefault, IsActive = isActive, SortOrder = sortOrder
        });
        await db.SaveChangesAsync();
    }

    private async Task<List<string>> GetDefaultsAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Markets.Where(m => m.IsDefault && m.StoreId != _otherStore.Id).Select(m => m.Name).ToListAsync();
    }

    private async Task<string?> GetCheckoutDefaultAsync()
    {
        using var scope = CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IMarketService>().ResolveMarketForCountryAsync("JP"))?.Name;
    }

    private async Task<StoreConfigSnapshotDto> ExportAsync()
    {
        using var scope = CreateScope();
        return await ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider).ExportAsync();
    }

    private async Task<ConfigSyncDiffResultDto> ImportAsync(StoreConfigSnapshotDto snapshot)
    {
        using var scope = CreateScope();
        var result = await ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider)
            .ImportAsync(new ConfigSyncImportRequestDto { Snapshot = snapshot, DryRun = false });
        result.Success.ShouldBeTrue(string.Join(" ", result.Messages.Select(m => m.Message)));
        return result.ResultObject!;
    }
}
