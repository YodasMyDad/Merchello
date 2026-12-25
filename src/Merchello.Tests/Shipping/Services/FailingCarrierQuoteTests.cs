using System.Collections.Concurrent;
using System.Net;
using Merchello.Core;
using Merchello.Core.Caching.Models;
using Merchello.Core.Caching.Services;
using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Cache;
using Xunit;

namespace Merchello.Tests.Shipping.Services;

/// <summary>
/// A carrier that is down must not slow down every shopper, and must not take the other carriers' rates with it.
/// </summary>
public class FailingCarrierQuoteTests
{
    private static readonly Guid WarehouseId = Guid.NewGuid();

    private readonly ManualTimeProvider _time = new();
    private readonly List<RegisteredShippingProvider> _providers = [];
    private readonly MerchelloSettings _settings = new() { StoreCurrencyCode = "GBP" };
    private readonly StoreContext _storeContext = new();
    private readonly CacheService _cache = new(
        new AppCaches(new ObjectCacheAppCache(), NoAppCache.Instance, new IsolatedCaches(_ => new ObjectCacheAppCache())),
        Options.Create(new CacheOptions()));

    private readonly ConcurrentQueue<string> _log = new();
    private int _goodCalls;
    private int _badCalls;
    private Func<CancellationToken, Task<ShippingRateQuote?>> _bad = _ => Task.FromResult<ShippingRateQuote?>(Refusal());

    public FailingCarrierQuoteTests()
    {
        AddCarrier("good", _ =>
        {
            _goodCalls++;
            return Task.FromResult<ShippingRateQuote?>(Rates("good", 7.50m));
        });
        AddCarrier("bad", ct =>
        {
            _badCalls++;
            return _bad(ct);
        });
    }

    [Fact]
    public async Task SameRequest_OneCarrierFails_IsNotAskedAgainForHalfAMinute()
    {
        for (var i = 0; i < 5; i++)
        {
            ShouldHaveGoodRate(await QuoteAsync());
        }

        _goodCalls.ShouldBe(1);
        _badCalls.ShouldBe(1);

        _time.Advance(TimeSpan.FromSeconds(31));
        ShouldHaveGoodRate(await QuoteAsync());

        _goodCalls.ShouldBe(1);
        _badCalls.ShouldBe(2);
    }

    [Fact]
    public async Task CarrierThrows_RecoversOnTheNextTry_ItsRatesAreBackAfterHalfAMinute()
    {
        _bad = _ => throw new HttpRequestException("connection refused");
        ShouldHaveGoodRate(await QuoteAsync());

        _bad = _ => Task.FromResult<ShippingRateQuote?>(Rates("bad", 9m));
        _time.Advance(TimeSpan.FromSeconds(31));
        var quotes = await QuoteAsync();

        quotes.Single(q => q.ProviderKey == "bad").ServiceLevels.Single().TotalCost.ShouldBe(9m);
        quotes.Single(q => q.ProviderKey == "good").ServiceLevels.Single().TotalCost.ShouldBe(7.50m);

        _time.Advance(TimeSpan.FromMinutes(5));
        await QuoteAsync();
        (_goodCalls, _badCalls).ShouldBe((1, 2));
    }

    [Fact]
    public async Task CarrierIsSlowAndFailsTwice_IsSkippedForOtherShoppersUntilOneTryWorks()
    {
        _bad = _ => FailAfter(TimeSpan.FromSeconds(10));
        await QuoteAsync("AA1 1AA");
        await QuoteAsync("AA1 1AB");
        _badCalls.ShouldBe(2);

        ShouldHaveGoodRate(await QuoteAsync("AA1 1AC"));
        ShouldHaveGoodRate(await QuoteAsync("AA1 1AD"));
        _badCalls.ShouldBe(2);

        _bad = _ => Task.FromResult<ShippingRateQuote?>(Rates("bad", 9m));
        _time.Advance(TimeSpan.FromSeconds(31));
        (await QuoteAsync("AA1 1AE")).ShouldContain(q => q.ProviderKey == "bad" && q.ServiceLevels.Count == 1);
        (await QuoteAsync("AA1 1AF")).ShouldContain(q => q.ProviderKey == "bad" && q.ServiceLevels.Count == 1);
        _badCalls.ShouldBe(4);
    }

    [Fact]
    public async Task CarrierStaysSlow_OnlyOneShopperPerHalfMinuteWaitsForIt()
    {
        _bad = _ => FailAfter(TimeSpan.FromSeconds(10));
        await QuoteAsync("AA1 1AA");
        await QuoteAsync("AA1 1AB");

        _time.Advance(TimeSpan.FromSeconds(31));
        await QuoteAsync("AA1 1AC");
        await QuoteAsync("AA1 1AD");
        await QuoteAsync("AA1 1AE");

        _badCalls.ShouldBe(3);
    }

    [Fact]
    public async Task CarrierRefusesQuickly_OtherShoppersStillGetTheirAnswer()
    {
        for (var i = 0; i < 6; i++)
        {
            await QuoteAsync($"AA1 {i}AA");
        }

        _badCalls.ShouldBe(6);
    }

    /// <summary>A carrier that works, but needs four seconds, also to say that a postcode does not exist.</summary>
    [Fact]
    public async Task SlowButHealthyCarrier_TwoShoppersMistypeTheirPostcode_TheThirdStillGetsItsRates()
    {
        _bad = _ => AnswerAfterFourSeconds(Refusal("Postcode ZZ9 9ZZ is not valid"));
        await QuoteAsync("ZZ9 9ZZ");
        await QuoteAsync("ZZ9 9ZX");

        _bad = _ => AnswerAfterFourSeconds(Rates("bad", 9m));
        var quotes = await QuoteAsync("AA1 1AA");

        quotes.ShouldContain(q => q.ProviderKey == "bad" && q.ServiceLevels.Count == 1);
    }

    [Theory]
    [InlineData("no connection", true)]
    [InlineData("HTTP 502", true)]
    [InlineData("HTTP 429", true)]
    [InlineData("time-out", true)]
    [InlineData("cancelled", true)]
    [InlineData("HTTP 400", false)]
    [InlineData("a bug in the provider", false)]
    public async Task ProviderThrowsAfterFourSeconds_OnlyAProblemOfTheCarrierCounts(string problem, bool isSkipped)
    {
        Exception exception = problem switch
        {
            "no connection" => new HttpRequestException("connection refused"),
            "HTTP 502" => new HttpRequestException("bad gateway", null, HttpStatusCode.BadGateway),
            "HTTP 429" => new HttpRequestException("slow down", null, HttpStatusCode.TooManyRequests),
            "HTTP 400" => new HttpRequestException("bad request", null, HttpStatusCode.BadRequest),
            "time-out" => new TimeoutException(),
            "cancelled" => new TaskCanceledException(),
            _ => new FormatException(problem)
        };
        _bad = async _ =>
        {
            await Task.Yield();
            _time.Advance(TimeSpan.FromSeconds(4));
            throw exception;
        };
        await QuoteAsync("AA1 1AA");
        await QuoteAsync("AA1 1AB");
        ShouldHaveGoodRate(await QuoteAsync("AA1 1AC"));

        _badCalls.ShouldBe(isSkipped ? 2 : 3);
    }

    [Theory]
    [InlineData(CarrierOutageKind.RateLimited, 2)]
    [InlineData(CarrierOutageKind.Unavailable, 4)]
    public async Task CarrierFailsAtOnce_IsOnlySkippedWhenItAsksForFewerRequests(CarrierOutageKind kind, int expectedCalls)
    {
        _bad = _ => Task.FromResult<ShippingRateQuote?>(Refusal() with { Outage = kind });
        for (var i = 0; i < 4; i++)
        {
            await QuoteAsync($"AA1 {i}AA");
        }

        _badCalls.ShouldBe(expectedCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CarrierGivesNoRates_ShopperGetsOurTextAndTheLogTheirs(bool isSkippedForTheLastShopper)
    {
        const string raw = "{\"error\":\"no route to 1 High Street, ZZ9 9ZZ\"}";
        _bad = _ => AnswerAfterFourSeconds(Refusal(raw) with
        {
            Outage = isSkippedForTheLastShopper ? CarrierOutageKind.Unavailable : null
        });

        foreach (var postcode in new[] { "ZZ9 9ZZ", "ZZ9 9ZX", "AA1 1AA" })
        {
            (await QuoteAsync(postcode)).Single(q => q.ProviderKey == "bad").Errors
                .ShouldBe(["bad has no delivery price for this address at the moment."]);
        }

        _badCalls.ShouldBe(isSkippedForTheLastShopper ? 2 : 3);
        _log.Count(line => line.Contains(raw)).ShouldBe(_badCalls);
    }

    /// <summary>Control: many shoppers at once, while the carrier is known to be dead.</summary>
    [Fact]
    public async Task DeadCarrier_TwentyShoppersAtOnce_OneWaits()
    {
        _bad = _ => FailAfter(TimeSpan.FromSeconds(4));
        await QuoteAsync("AA1 1AA");
        await QuoteAsync("AA1 1AB");
        _time.Advance(TimeSpan.FromSeconds(31));
        _badCalls = 0;

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => QuoteAsync($"BB{i} 1AA"))));

        _badCalls.ShouldBe(1);
    }

    /// <summary>The provider hides the time-out, like many do.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProviderHidesTheTimeOut_StillCountsAndTheLogNamesTheSetting(bool answersNull)
    {
        _settings.CarrierQuoteTimeoutSeconds = 1;
        _bad = async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(_ => { }, TaskScheduler.Default);
            return answersNull ? null : Refusal("cancelled");
        };

        await QuoteAsync("AA1 1AA").WaitAsync(TimeSpan.FromSeconds(20));
        await QuoteAsync("AA1 1AB").WaitAsync(TimeSpan.FromSeconds(20));
        await QuoteAsync("AA1 1AC").WaitAsync(TimeSpan.FromSeconds(20));

        _badCalls.ShouldBe(2);
        _log.Count(line => line.Contains("Merchello:CarrierQuoteTimeoutSeconds (1 seconds)")).ShouldBe(2);
    }

    [Fact]
    public async Task CarrierDoesNotAnswer_IsGivenUpAfterTheConfiguredTime()
    {
        _settings.CarrierQuoteTimeoutSeconds = 1;
        _bad = async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null;
        };

        var quotes = await QuoteAsync().WaitAsync(TimeSpan.FromSeconds(20));

        ShouldHaveGoodRate(quotes);
    }

    [Fact]
    public async Task ShopperLeaves_SaysNothingAboutTheCarrier()
    {
        for (var i = 0; i < 3; i++)
        {
            using var shopper = new CancellationTokenSource();
            _bad = _ =>
            {
                _time.Advance(TimeSpan.FromSeconds(10));
                shopper.Cancel();
                return Task.FromResult<ShippingRateQuote?>(Refusal());
            };
            await Should.ThrowAsync<OperationCanceledException>(() => QuoteAsync(cancellationToken: shopper.Token));
        }

        _bad = _ => Task.FromResult<ShippingRateQuote?>(Rates("bad", 9m));
        (await QuoteAsync()).ShouldContain(q => q.ProviderKey == "bad" && q.ServiceLevels.Count == 1);
    }

    [Fact]
    public async Task CarrierIsDownForOneStore_AnotherStoreStillAsksIt()
    {
        _bad = _ => FailAfter(TimeSpan.FromSeconds(10));
        using (_storeContext.BeginScope(Guid.NewGuid(), "one"))
        {
            await QuoteAsync("AA1 1AA");
            await QuoteAsync("AA1 1AB");
            await QuoteAsync("AA1 1AC");
            _badCalls.ShouldBe(2);
        }

        using (_storeContext.BeginScope(Guid.NewGuid(), "two"))
        {
            await QuoteAsync("AA1 1AC");
        }

        _badCalls.ShouldBe(3);
    }

    [Fact]
    public async Task MerchantChangesCarrierSettings_CarrierIsAskedAgainAtOnce()
    {
        _bad = _ => FailAfter(TimeSpan.FromSeconds(10));
        await QuoteAsync("AA1 1AA");
        await QuoteAsync("AA1 1AB");
        await QuoteAsync("AA1 1AC");
        _badCalls.ShouldBe(2);

        await _cache.RemoveByTagAsync(Constants.CacheTags.ShippingQuotes);
        await QuoteAsync("AA1 1AC");

        _badCalls.ShouldBe(3);
    }

    private async Task<ShippingRateQuote?> FailAfter(TimeSpan duration)
    {
        await Task.Yield();
        _time.Advance(duration);
        return Refusal() with { Outage = CarrierOutageKind.Unavailable };
    }

    private async Task<ShippingRateQuote?> AnswerAfterFourSeconds(ShippingRateQuote answer)
    {
        await Task.Yield();
        _time.Advance(TimeSpan.FromSeconds(4));
        return answer;
    }

    private static void ShouldHaveGoodRate(IReadOnlyCollection<ShippingRateQuote> quotes)
    {
        quotes.Single(q => q.ProviderKey == "good").ServiceLevels.Single().TotalCost.ShouldBe(7.50m);
        quotes.Where(q => q.ProviderKey == "bad").SelectMany(q => q.ServiceLevels).ShouldBeEmpty();
    }

    private static ShippingRateQuote Refusal(string error = "No rates") =>
        new() { ProviderKey = "bad", ProviderName = "bad", ServiceLevels = [], Errors = [error] };

    private static ShippingRateQuote Rates(string key, decimal cost) => new()
    {
        ProviderKey = key,
        ProviderName = key,
        ServiceLevels = [new ShippingServiceLevel { ServiceCode = "S", ServiceName = "Standard", TotalCost = cost, CurrencyCode = "GBP" }]
    };

    private void AddCarrier(string key, Func<CancellationToken, Task<ShippingRateQuote?>> answer)
    {
        var provider = new Mock<IShippingProvider>();
        provider.Setup(p => p.Metadata).Returns(new ShippingProviderMetadata
        {
            Key = key,
            DisplayName = key,
            ConfigCapabilities = new ProviderConfigCapabilities { UsesLiveRates = true }
        });
        provider.Setup(p => p.IsAvailableFor(It.IsAny<ShippingQuoteRequest>())).Returns(true);
        provider
            .Setup(p => p.GetRatesForAllServicesAsync(
                It.IsAny<ShippingQuoteRequest>(), It.IsAny<WarehouseProviderConfig>(), It.IsAny<CancellationToken>()))
            .Returns((ShippingQuoteRequest _, WarehouseProviderConfig _, CancellationToken ct) => answer(ct));
        _providers.Add(new RegisteredShippingProvider(
            provider.Object, new ShippingProviderConfiguration { ProviderKey = key, IsEnabled = true }));
    }

    /// <summary>Every call is a new request with its own service, like in the shop. Only the cache is shared.</summary>
    private async Task<IReadOnlyCollection<ShippingRateQuote>> QuoteAsync(
        string postcode = "AA1 1AA",
        CancellationToken cancellationToken = default)
    {
        var providerManager = new Mock<IShippingProviderManager>();
        providerManager.Setup(m => m.GetEnabledProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_providers);
        var warehouseConfigs = new Mock<IWarehouseProviderConfigService>();
        warehouseConfigs
            .Setup(m => m.GetByWarehouseAsync(WarehouseId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<WarehouseProviderConfig>());

        var service = new ShippingQuoteService(
            efCoreScopeProvider: null!,
            providerManager.Object,
            Mock.Of<IShippingCostResolver>(),
            warehouseConfigs.Object,
            _cache,
            Options.Create(_settings),
            Mock.Of<ICurrencyService>(),
            new RecordingWarningLogger<ShippingQuoteService>(_log),
            storeContext: _storeContext,
            timeProvider: _time);

        return await service.GetQuotesForWarehouseAsync(
            new GetWarehouseQuotesParameters
            {
                WarehouseId = WarehouseId,
                WarehouseAddress = new Address { CountryCode = "GB", PostalCode = "SW1A 1AA" },
                Packages = [new ShipmentPackage(1m)],
                DestinationCountry = "GB",
                DestinationPostal = postcode,
                Currency = "GBP"
            },
            cancellationToken);
    }
}
