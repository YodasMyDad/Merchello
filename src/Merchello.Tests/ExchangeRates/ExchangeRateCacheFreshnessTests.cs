using System.Text.Json;
using Merchello.Core.Caching.Models;
using Merchello.Core.Caching.Services;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.ExchangeRates.Services;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.ExchangeRates;

/// <summary>
/// Two stores, one in USD and one in EUR, share one exchange rate provider and so one database row.
/// Every call here has an empty memory cache, as after a restart.
/// </summary>
[Collection("Integration Tests")]
public class ExchangeRateCacheFreshnessTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly Dictionary<string, int> _fetches = new() { ["USD"] = 0, ["EUR"] = 0 };

    public ExchangeRateCacheFreshnessTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task GetSnapshot_WhenOnlyTheOtherCurrencyWasRefreshed_FetchesItsOwnRates()
    {
        await CreateCache("USD").GetSnapshotAsync();
        await CreateCache("EUR").GetSnapshotAsync();
        await AgeAsync("USD", TimeSpan.FromDays(3));
        await CreateCache("EUR").RefreshAsync();
        _fetches["USD"].ShouldBe(1);

        var snapshot = await CreateCache("USD").GetSnapshotAsync();

        _fetches["USD"].ShouldBe(2);
        snapshot!.BaseCurrency.ShouldBe("USD");
        snapshot.Rates["GBP"].ShouldBe(2m);
    }

    [Fact]
    public async Task GetSnapshot_WhenBothAreFresh_FetchesNothing()
    {
        await CreateCache("USD").GetSnapshotAsync();
        await CreateCache("EUR").GetSnapshotAsync();

        for (var i = 0; i < 3; i++)
        {
            (await CreateCache("USD").GetSnapshotAsync())!.BaseCurrency.ShouldBe("USD");
            (await CreateCache("EUR").GetSnapshotAsync())!.BaseCurrency.ShouldBe("EUR");
        }

        _fetches.Values.ShouldAllBe(x => x == 1);
    }

    [Fact]
    public async Task GetSnapshot_WithRatesSavedByAnEarlierVersion_RefreshesEachCurrencyOnceAndKeepsTheOther()
    {
        // Earlier versions kept one fetch time for all base currencies.
        await SaveRowAsync(JsonSerializer.Serialize(new
        {
            SnapshotsByBaseCurrency = new Dictionary<string, ExchangeRateSnapshot>
            {
                ["USD"] = CreateSnapshot("USD", 7m),
                ["EUR"] = CreateSnapshot("EUR", 8m)
            }
        }));

        (await CreateCache("USD").GetSnapshotAsync())!.Rates["GBP"].ShouldBe(1m);
        (await CreateCache("USD").GetSnapshotAsync())!.Rates["GBP"].ShouldBe(1m);
        _fetches["USD"].ShouldBe(1);
        _fetches["EUR"].ShouldBe(0);

        (await CreateCache("EUR", isProviderDown: true).GetSnapshotAsync())!.Rates["GBP"].ShouldBe(8m);
        (await CreateCache("EUR").GetSnapshotAsync())!.Rates["GBP"].ShouldBe(1m);
    }

    [Fact]
    public async Task GetSnapshot_WithOneCurrencySavedByAnEarlierVersion_UsesTheTimeOfTheRow()
    {
        await SaveRowAsync(JsonSerializer.Serialize(CreateSnapshot("USD", 7m)));

        (await CreateCache("USD").GetSnapshotAsync())!.Rates["GBP"].ShouldBe(7m);
        _fetches["USD"].ShouldBe(0);
    }

    [Fact]
    public async Task GetSnapshot_GivesTheFetchTimeOfItsOwnBaseCurrency()
    {
        await CreateCache("USD").GetSnapshotAsync();
        await CreateCache("EUR").GetSnapshotAsync();
        await AgeAsync("USD", TimeSpan.FromMinutes(30));

        var dollars = await CreateCache("USD").GetSnapshotAsync();
        var euros = await CreateCache("EUR").GetSnapshotAsync();

        dollars!.FetchedAtUtc!.Value.ShouldBe(DateTime.UtcNow.AddMinutes(-30), TimeSpan.FromMinutes(5));
        euros!.FetchedAtUtc!.Value.ShouldBe(DateTime.UtcNow, TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task GetSnapshot_WithASharedFetchTimeFromAnEarlierVersion_GivesNoFetchTime()
    {
        await SaveRowAsync(JsonSerializer.Serialize(new
        {
            SnapshotsByBaseCurrency = new Dictionary<string, ExchangeRateSnapshot>
            {
                ["USD"] = CreateSnapshot("USD", 7m),
                ["EUR"] = CreateSnapshot("EUR", 8m)
            }
        }));

        (await CreateCache("EUR", isProviderDown: true).GetSnapshotAsync())!.FetchedAtUtc.ShouldBeNull();
    }

    private ExchangeRateCache CreateCache(string storeCurrency, bool isProviderDown = false)
    {
        var provider = new Mock<IExchangeRateProvider>();
        provider.SetupGet(x => x.Metadata).Returns(new ExchangeRateProviderMetadata("frankfurter", "Frankfurter", null, null, false, []));
        provider
            .Setup(x => x.GetRatesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string baseCurrency, CancellationToken _) => isProviderDown
                ? new ExchangeRateResult(false, baseCurrency, new Dictionary<string, decimal>(), DateTime.UtcNow, "Down")
                : new ExchangeRateResult(true, baseCurrency, new Dictionary<string, decimal> { ["GBP"] = ++_fetches[baseCurrency] }, DateTime.UtcNow.Date, null));
        var providerManager = new Mock<IExchangeRateProviderManager>();
        providerManager
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredExchangeRateProvider(provider.Object, new ExchangeRateProviderSetting { ProviderKey = "frankfurter", IsEnabled = true }));

        return new ExchangeRateCache(
            new CacheService(
                new AppCaches(new ObjectCacheAppCache(), NoAppCache.Instance, new IsolatedCaches(_ => new ObjectCacheAppCache())),
                Options.Create(new CacheOptions())),
            providerManager.Object,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = storeCurrency }),
            Options.Create(new ExchangeRateOptions { RefreshIntervalMinutes = 60, CacheTtlMinutes = 60 }),
            NullLogger<ExchangeRateCache>.Instance);
    }

    private static ExchangeRateSnapshot CreateSnapshot(string baseCurrency, decimal poundRate) =>
        new("frankfurter", baseCurrency, new Dictionary<string, decimal> { ["GBP"] = poundRate }, DateTime.UtcNow);

    private async Task SaveRowAsync(string json)
    {
        _fixture.DbContext.ProviderConfigurations.Add(new ExchangeRateProviderSetting
        {
            ProviderKey = "frankfurter",
            IsEnabled = true,
            LastRatesJson = json,
            LastFetchedAt = DateTime.UtcNow,
            CreateDate = DateTime.UtcNow,
            UpdateDate = DateTime.UtcNow
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>Makes the rates of one base currency older, as when its store had no visitors for some days.</summary>
    private async Task AgeAsync(string baseCurrency, TimeSpan age)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var row = _fixture.DbContext.ProviderConfigurations.OfType<ExchangeRateProviderSetting>().Single();
        var json = System.Text.Json.Nodes.JsonNode.Parse(row.LastRatesJson!)!;
        json["SnapshotsByBaseCurrency"]![baseCurrency]!["TimestampUtc"] = DateTime.UtcNow - age;
        if (json["FetchedAtUtcByBaseCurrency"] is { } fetched)
        {
            fetched[baseCurrency] = DateTime.UtcNow - age;
        }

        row.LastRatesJson = json.ToJsonString();
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }
}
