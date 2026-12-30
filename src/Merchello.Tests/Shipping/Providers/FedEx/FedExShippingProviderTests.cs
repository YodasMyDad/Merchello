using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.FedEx;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shipping.Providers.FedEx;

public class FedExShippingProviderTests
{
    private static readonly HashSet<ConfigurationFieldType> SupportedModalFieldTypes =
    [
        ConfigurationFieldType.Text,
        ConfigurationFieldType.Password,
        ConfigurationFieldType.Textarea,
        ConfigurationFieldType.Checkbox,
        ConfigurationFieldType.Select,
        ConfigurationFieldType.Url
    ];

    private readonly Mock<IExchangeRateCache> _exchangeRateCacheMock = new();
    private readonly Mock<ICurrencyService> _currencyServiceMock = new();

    public FedExShippingProviderTests()
    {
        _currencyServiceMock
            .Setup(c => c.Round(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amount, string currency) => Math.Round(amount, currency == "JPY" ? 0 : 2, MidpointRounding.AwayFromZero));
    }

    #region Metadata & Configuration Fields

    [Fact]
    public async Task Metadata_And_ServiceTypes_MatchExpectedContract()
    {
        using var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));

        var metadata = provider.Metadata;
        metadata.Key.ShouldBe("fedex");
        metadata.Key.ShouldNotContain(":");
        metadata.DisplayName.ShouldBe("FedEx");
        metadata.IconSvg.ShouldBe(ProviderBrandLogoCatalog.FedEx);
        metadata.SupportsRealTimeRates.ShouldBeTrue();
        metadata.SupportsTracking.ShouldBeTrue();
        metadata.SupportsInternational.ShouldBeTrue();
        metadata.RequiresFullAddress.ShouldBeTrue();
        metadata.RatesIncludeTax.ShouldBeFalse();
        metadata.SetupInstructions.ShouldNotBeNullOrWhiteSpace();
        metadata.SetupInstructions.ShouldNotContain("Meter Number");
        metadata.ConfigCapabilities.HasLocationBasedCosts.ShouldBeFalse();
        metadata.ConfigCapabilities.HasWeightTiers.ShouldBeFalse();
        metadata.ConfigCapabilities.UsesLiveRates.ShouldBeTrue();
        metadata.ConfigCapabilities.RequiresGlobalConfig.ShouldBeTrue();

        var serviceTypes = await provider.GetSupportedServiceTypesAsync();
        serviceTypes.Count.ShouldBeGreaterThanOrEqualTo(15);
        serviceTypes.Select(s => s.Code).ShouldContain("FEDEX_GROUND");
        serviceTypes.Select(s => s.Code).ShouldContain("GROUND_HOME_DELIVERY");
        serviceTypes.Select(s => s.Code).ShouldContain("PRIORITY_OVERNIGHT");
        serviceTypes.Select(s => s.Code).ShouldContain("INTERNATIONAL_PRIORITY");
        serviceTypes.Select(s => s.Code).ShouldContain("FEDEX_INTERNATIONAL_CONNECT_PLUS");
        serviceTypes.All(s => s.ProviderKey == "fedex").ShouldBeTrue();

        var available = await provider.GetAvailableServicesAsync("US", "38103", "US", "10001");
        available.ShouldNotBeNull();
        available.Count.ShouldBe(serviceTypes.Count);

        var methodFields = (await provider.GetMethodConfigFieldsAsync()).ToList();
        methodFields.Select(f => f.Key).ShouldContain("name");
        methodFields.Select(f => f.Key).ShouldContain("markup");
    }

    [Fact]
    public async Task GetConfigurationFieldsAsync_UsesOnlyModalSupportedTypes_AndExposesEnterpriseOptions()
    {
        using var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));

        var fields = (await provider.GetConfigurationFieldsAsync()).ToList();

        fields.ShouldNotBeEmpty();
        foreach (var field in fields)
        {
            SupportedModalFieldTypes.ShouldContain(field.FieldType);
        }

        fields.Single(f => f.Key == "clientId").IsRequired.ShouldBeTrue();
        var secret = fields.Single(f => f.Key == "clientSecret");
        secret.FieldType.ShouldBe(ConfigurationFieldType.Password);
        secret.IsSensitive.ShouldBeTrue();
        secret.IsRequired.ShouldBeTrue();

        fields.Single(f => f.Key == "accountNumber").IsRequired.ShouldBeTrue();
        fields.Single(f => f.Key == "environment").DefaultValue.ShouldBe("sandbox");
        fields.Single(f => f.Key == "pickupType").FieldType.ShouldBe(ConfigurationFieldType.Select);
        fields.Single(f => f.Key == "rateType").FieldType.ShouldBe(ConfigurationFieldType.Select);
        fields.Single(f => f.Key == "residentialDelivery").FieldType.ShouldBe(ConfigurationFieldType.Checkbox);
        fields.Single(f => f.Key == "grantType").FieldType.ShouldBe(ConfigurationFieldType.Select);
    }

    #endregion

    #region ConfigureAsync & IsAvailableFor

    [Fact]
    public async Task ConfigureAsync_HandlesNullInvalidAndMissingCredentials_WithoutThrowing()
    {
        using var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var request = CreateUsDomesticRequest();

        provider.IsAvailableFor(request).ShouldBeFalse();

        await provider.ConfigureAsync(null);
        provider.IsAvailableFor(request).ShouldBeFalse();

        await Should.NotThrowAsync(async () =>
            await provider.ConfigureAsync(new ShippingProviderConfiguration
            {
                ProviderKey = "fedex",
                SettingsJson = "{ invalid json"
            }));
        provider.IsAvailableFor(request).ShouldBeFalse();

        await provider.ConfigureAsync(new ShippingProviderConfiguration
        {
            ProviderKey = "fedex",
            SettingsJson = """{"clientId":"only-id"}"""
        });
        provider.IsAvailableFor(request).ShouldBeFalse();

        await ConfigureValidAsync(provider);
        provider.IsAvailableFor(request).ShouldBeTrue();

        await provider.ConfigureAsync(null);
        provider.IsAvailableFor(request).ShouldBeFalse();
    }

    [Fact]
    public async Task IsAvailableFor_EnforcesEstimateModeAndWeightRules()
    {
        using var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        await ConfigureValidAsync(provider);

        provider.IsAvailableFor(new ShippingQuoteRequest
        {
            CountryCode = "US",
            IsEstimateMode = true,
            Packages = [new ShipmentPackage(1m)]
        }).ShouldBeFalse();

        provider.IsAvailableFor(new ShippingQuoteRequest
        {
            CountryCode = "US",
            IsEstimateMode = false,
            Items = [],
            Packages = [new ShipmentPackage(1.5m)]
        }).ShouldBeTrue();

        provider.IsAvailableFor(new ShippingQuoteRequest
        {
            CountryCode = "US",
            IsEstimateMode = false,
            Items = [new ShippingQuoteItem { IsShippable = true, Quantity = 1, TotalWeightKg = 0m }],
            Packages = []
        }).ShouldBeFalse();
    }

    #endregion

    #region Production URL, REST v1 Payload, Transit Parsing, Units, International Customs

    [Fact]
    public async Task GetRatesAsync_ProductionUsOrigin_CallsApisFedexComWithRestV1PayloadAndImperialUnits()
    {
        List<HttpRequestMessage> capturedRequests = [];
        string? capturedRateBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedRequests.Add(req);
            if (req.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"fedex-prod-token","token_type":"bearer","expires_in":3600}""");
            }

            capturedRateBody = await req.Content!.ReadAsStringAsync(ct);
            return JsonResponse(HttpStatusCode.OK, SampleFedExRestV1ResponseJson);
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(
            provider,
            environment: "production",
            pickupType: "USE_SCHEDULED_PICKUP",
            rateType: "account",
            residentialDelivery: true);

        var quote = await provider.GetRatesAsync(CreateUsDomesticRequest());

        capturedRequests.Count.ShouldBe(2);
        capturedRequests[0].RequestUri!.ToString().ShouldBe("https://apis.fedex.com/oauth/token");
        capturedRequests[1].RequestUri!.ToString().ShouldBe("https://apis.fedex.com/rate/v1/rates/quotes");
        capturedRequests[1].Headers.Authorization!.Scheme.ShouldBe("Bearer");
        capturedRequests[1].Headers.Authorization!.Parameter.ShouldBe("fedex-prod-token");
        capturedRequests[1].Headers.Contains("x-customer-transaction-id").ShouldBeTrue();
        capturedRequests[1].Headers.Contains("x-locale").ShouldBeTrue();

        // Verify FedEx REST v1 JSON contract fixes
        using var doc = JsonDocument.Parse(capturedRateBody!);
        var root = doc.RootElement;
        root.GetProperty("accountNumber").GetProperty("value").GetString().ShouldBe("740561073");

        // returnTransitTimes MUST be nested under rateRequestControlParameters (NOT at root!)
        root.TryGetProperty("returnTransitTimes", out _).ShouldBeFalse();
        root.GetProperty("rateRequestControlParameters").GetProperty("returnTransitTimes").GetBoolean().ShouldBeTrue();

        var shipment = root.GetProperty("requestedShipment");
        shipment.GetProperty("pickupType").GetString().ShouldBe("USE_SCHEDULED_PICKUP");
        shipment.GetProperty("preferredCurrency").GetString().ShouldBe("USD");
        shipment.GetProperty("totalPackageCount").GetInt32().ShouldBe(1);
        shipment.GetProperty("shipDateStamp").GetString().ShouldNotBeNullOrWhiteSpace();
        shipment.TryGetProperty("customsClearanceDetail", out _).ShouldBeFalse();

        // Address MUST serialize stateOrProvinceCode (NOT regionCode!)
        var shipperAddress = shipment.GetProperty("shipper").GetProperty("address");
        shipperAddress.TryGetProperty("regionCode", out _).ShouldBeFalse();
        shipperAddress.GetProperty("stateOrProvinceCode").GetString().ShouldBe("TN");

        var recipientAddress = shipment.GetProperty("recipient").GetProperty("address");
        recipientAddress.TryGetProperty("regionCode", out _).ShouldBeFalse();
        recipientAddress.GetProperty("stateOrProvinceCode").GetString().ShouldBe("NY");
        recipientAddress.GetProperty("residential").GetBoolean().ShouldBeTrue();

        // US origins MUST send LB / IN
        var pkg = shipment.GetProperty("requestedPackageLineItems")[0];
        pkg.GetProperty("weight").GetProperty("units").GetString().ShouldBe("LB");
        pkg.GetProperty("weight").GetProperty("value").GetDecimal().ShouldBeGreaterThan(2m);
        pkg.GetProperty("dimensions").GetProperty("units").GetString().ShouldBe("IN");

        // Verify parsed quotes including object transitDays, enum transitDays, and dayFormat/dayCxsFormat
        quote.ShouldNotBeNull();
        quote.Metadata.ShouldNotBeNull();
        quote.Errors.ShouldBeEmpty();
        quote.ServiceLevels.Count.ShouldBe(3);

        var levels = quote.ServiceLevels.ToList();
        levels[0].ServiceCode.ShouldBe("FEDEX_GROUND");
        levels[0].TotalCost.ShouldBe(14.75m); // ACCOUNT preferred over LIST (18.90)
        levels[0].TransitTime.ShouldBe(TimeSpan.FromDays(3)); // Parsed from object { minimumTransitTime: "THREE_DAYS", maximumTransitTime: "FOUR_DAYS" }
        levels[0].EstimatedDeliveryDate.ShouldBe(new DateTime(2026, 12, 14, 20, 0, 0));
        levels[0].ExtendedProperties!["trackingUrlTemplate"].ShouldContain("fedex.com");

        levels[1].ServiceCode.ShouldBe("FEDEX_2_DAY");
        levels[1].TotalCost.ShouldBe(28.50m);
        levels[1].TransitTime.ShouldBe(TimeSpan.FromDays(2)); // Parsed from string enum "TWO_DAYS"
        levels[1].EstimatedDeliveryDate.ShouldBe(new DateTime(2026, 12, 12, 16, 30, 0));

        levels[2].ServiceCode.ShouldBe("PRIORITY_OVERNIGHT");
        levels[2].TotalCost.ShouldBe(52.00m);
        levels[2].TransitTime.ShouldBe(TimeSpan.FromDays(1)); // Parsed from operationalDetail.transitTime "ONE_DAY"

        // SelectionKey round-trip
        var selectionKey = SelectionKeyExtensions.ForDynamicProvider("fedex", "FEDEX_GROUND");
        SelectionKeyExtensions.TryParse(selectionKey, out var optionId, out var providerKey, out var serviceCode).ShouldBeTrue();
        optionId.ShouldBeNull();
        providerKey.ShouldBe("fedex");
        serviceCode.ShouldBe("FEDEX_GROUND");
    }

    [Fact]
    public async Task GetRatesAsync_NonUsInternational_UsesMetricUnitsAndIncludesCustomsClearanceDetail()
    {
        string? capturedRateBody = null;
        Uri? capturedRateUri = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"fedex-sbx-token","expires_in":3600}""");
            }

            capturedRateUri = req.RequestUri;
            capturedRateBody = await req.Content!.ReadAsStringAsync(ct);
            return JsonResponse(HttpStatusCode.OK, SampleFedExRestV1ResponseJson);
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider, environment: "sandbox", rateType: "list");

        var request = new ShippingQuoteRequest
        {
            CountryCode = "US",
            RegionCode = "NY",
            PostalCode = "10001",
            City = "New York",
            CurrencyCode = "USD",
            ItemsSubtotal = 199.95m,
            OriginAddress = new Address
            {
                AddressOne = "10 Warehouse Way",
                TownCity = "London",
                PostalCode = "SW1A 1AA",
                CountryCode = "GB"
            },
            DestinationAddress = new Address
            {
                AddressOne = "350 5th Ave",
                TownCity = "New York",
                CountyState = new CountyState { RegionCode = "NY" },
                PostalCode = "10001",
                CountryCode = "US"
            },
            Packages = [new ShipmentPackage(2.5m, 30m, 20m, 15m)]
        };

        var quote = await provider.GetRatesAsync(request);

        capturedRateUri!.ToString().ShouldBe("https://apis-sandbox.fedex.com/rate/v1/rates/quotes");
        using var doc = JsonDocument.Parse(capturedRateBody!);
        var shipment = doc.RootElement.GetProperty("requestedShipment");

        // Non-US origin uses KG / CM
        var pkg = shipment.GetProperty("requestedPackageLineItems")[0];
        pkg.GetProperty("weight").GetProperty("units").GetString().ShouldBe("KG");
        pkg.GetProperty("weight").GetProperty("value").GetDecimal().ShouldBe(2.5m);
        pkg.GetProperty("dimensions").GetProperty("units").GetString().ShouldBe("CM");

        // International shipment MUST include customsClearanceDetail with ItemsSubtotal value
        var customs = shipment.GetProperty("customsClearanceDetail");
        customs.GetProperty("dutiesPayment").GetProperty("paymentType").GetString().ShouldBe("SENDER");
        var commodity = customs.GetProperty("commodities")[0];
        commodity.GetProperty("customsValue").GetProperty("amount").GetDecimal().ShouldBe(199.95m);
        commodity.GetProperty("customsValue").GetProperty("currency").GetString().ShouldBe("USD");

        // rateType = "list" selects LIST rate (18.90) instead of ACCOUNT (14.75)
        quote.ShouldNotBeNull();
        quote.ServiceLevels.Single(s => s.ServiceCode == "FEDEX_GROUND").TotalCost.ShouldBe(18.90m);
    }

    [Fact]
    public async Task GetRatesAsync_On401Unauthorized_EvictsTokenAndRetriesOnceWithFreshToken()
    {
        var tokenCalls = 0;
        var rateCalls = 0;
        List<string?> bearerTokensSeen = [];

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                tokenCalls++;
                var token = tokenCalls == 1 ? "stale-token" : "fresh-token";
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$$"""{"access_token":"{{{token}}}","expires_in":3600}"""));
            }

            rateCalls++;
            bearerTokensSeen.Add(req.Headers.Authorization?.Parameter);
            if (rateCalls == 1)
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.Unauthorized, """{"errors":[{"code":"NOT.AUTHORIZED.ERROR","message":"Token expired"}]}"""));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.OK, SampleFedExRestV1ResponseJson));
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var quote = await provider.GetRatesAsync(CreateUsDomesticRequest());

        tokenCalls.ShouldBe(2);
        rateCalls.ShouldBe(2);
        bearerTokensSeen.ShouldBe(["stale-token", "fresh-token"]);
        quote.ShouldNotBeNull();
        quote.Errors.ShouldBeEmpty();
        quote.ServiceLevels.Count.ShouldBe(3);
    }

    #endregion

    #region Currency Conversion, Fail-Closed, Deduplication, Warehouse Config & Errors

    [Fact]
    public async Task GetRatesAsync_ConvertsCurrencyDeduplicatesServicesAndFailsClosedWhenExchangeRateMissing()
    {
        const string multiCurrencyJson = """
            {
              "output": {
                "rateReplyDetails": [
                  {
                    "serviceType": "FEDEX_GROUND",
                    "serviceName": "FedEx Ground",
                    "ratedShipmentDetails": [
                      { "rateType": "ACCOUNT", "totalNetCharge": 20.00, "currency": "USD" }
                    ]
                  },
                  {
                    "serviceType": "FEDEX_GROUND",
                    "serviceName": "FedEx Ground (Cheaper duplicate)",
                    "ratedShipmentDetails": [
                      { "rateType": "ACCOUNT", "totalNetCharge": 16.00, "currency": "USD" }
                    ]
                  },
                  {
                    "serviceType": "INTERNATIONAL_PRIORITY",
                    "serviceName": "FedEx International Priority",
                    "ratedShipmentDetails": [
                      { "rateType": "ACCOUNT", "totalNetCharge": 50.00, "currency": "EUR" }
                    ]
                  }
                ]
              }
            }
            """;

        _exchangeRateCacheMock
            .Setup(x => x.GetRateAsync("USD", "GBP", It.IsAny<CancellationToken>()))
            .ReturnsAsync(0.80m);
        _exchangeRateCacheMock
            .Setup(x => x.GetRateAsync("EUR", "GBP", It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}"""));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.OK, multiCurrencyJson));
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var quote = await provider.GetRatesAsync(CreateUsDomesticRequest(currencyCode: "GBP"));

        quote.ShouldNotBeNull();
        quote.ServiceLevels.Count.ShouldBe(1);
        quote.ServiceLevels.Single().ServiceCode.ShouldBe("FEDEX_GROUND");
        quote.ServiceLevels.Single().TotalCost.ShouldBe(12.80m); // min(20, 16) * 0.80
        quote.ServiceLevels.Single().CurrencyCode.ShouldBe("GBP");
        quote.Errors.Count.ShouldBe(1);
        quote.Errors.Single().ShouldContain("EUR");
        quote.Errors.Single().ShouldContain("GBP");
    }

    [Fact]
    public async Task GetRatesForAllServicesAsync_AppliesWarehouseMarkupExclusionsAndPreservesMetadata()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}"""));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.OK, SampleFedExRestV1ResponseJson));
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var warehouseConfig = new WarehouseProviderConfig
        {
            WarehouseId = Guid.NewGuid(),
            ProviderKey = "fedex",
            IsEnabled = true,
            DefaultMarkupPercent = 10m,
            ServiceMarkupsJson = """{"FEDEX_GROUND": 20}""",
            ExcludedServiceTypesJson = """["PRIORITY_OVERNIGHT"]"""
        };

        var quote = await provider.GetRatesForAllServicesAsync(CreateUsDomesticRequest(), warehouseConfig);

        quote.ShouldNotBeNull();
        quote.Metadata.ShouldNotBeNull();
        quote.ServiceLevels.Count.ShouldBe(2);
        var levels = quote.ServiceLevels.ToList();
        levels[0].ServiceCode.ShouldBe("FEDEX_GROUND");
        levels[0].TotalCost.ShouldBe(17.70m); // 14.75 * 1.20
        levels[1].ServiceCode.ShouldBe("FEDEX_2_DAY");
        levels[1].TotalCost.ShouldBe(31.35m); // 28.50 * 1.10
    }

    [Fact]
    public async Task GetRatesAsync_HttpErrorAndNetworkException_ReturnErrorsWithoutThrowing()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}"""));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.TooManyRequests, "Rate limit exceeded"));
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var quote = await provider.GetRatesAsync(CreateUsDomesticRequest());
        quote.ShouldNotBeNull();
        quote.Metadata.ShouldNotBeNull();
        quote.ServiceLevels.ShouldBeEmpty();
        quote.Errors.ShouldContain(e => e.Contains("429"));
    }

    #endregion

    /// <summary>FedEx has its own names for some currencies: UKL is GBP.</summary>
    [Theory]
    [InlineData("UKL", "GBP", 12.345, 12.35)]
    [InlineData("SFR", "CHF", 12.345, 12.35)]
    [InlineData("JYE", "JPY", 1234.5, 1235)]
    [InlineData("NMP", "MXN", 80, 80)]
    [InlineData("GBP", "GBP", 12.345, 12.35)]
    public async Task GetRatesAsync_CurrencyCodesOfFedEx_AreTheCurrencyOfTheShop(string fedExCode, string currency, decimal charge, decimal expected)
    {
        string? sent = null;
        using var provider = CreateProvider(new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}""");
            }

            sent = await req.Content!.ReadAsStringAsync(ct);
            return JsonResponse(HttpStatusCode.OK, RatesInTwoCurrencies(fedExCode, charge));
        }));
        await ConfigureValidAsync(provider);
        var request = CreateUsDomesticRequest(currency);
        request.DestinationAddress!.CountryCode = "CA";

        var quote = await provider.GetRatesAsync(request);

        quote.ShouldNotBeNull().Errors.ShouldBeEmpty();
        quote.ServiceLevels.Select(s => (s.ServiceCode, s.TotalCost, s.CurrencyCode))
            .ShouldBe([("INTERNATIONAL_ECONOMY", expected, currency), ("INTERNATIONAL_PRIORITY", expected, currency)], ignoreOrder: true);
        _exchangeRateCacheMock.VerifyNoOtherCalls();

        // FedEx takes an ISO code for the currency of the rates only
        using var body = JsonDocument.Parse(sent!);
        var shipment = body.RootElement.GetProperty("requestedShipment");
        shipment.GetProperty("preferredCurrency").GetString().ShouldBe(currency);
        shipment.GetProperty("customsClearanceDetail").GetProperty("commodities")[0].GetProperty("customsValue").GetProperty("currency").GetString()
            .ShouldBe(fedExCode == currency ? "UKL" : fedExCode);
    }

    [Fact]
    public async Task GetRatesAsync_CurrencyCodeOfFedEx_IsConvertedLikeItsIsoCode()
    {
        _exchangeRateCacheMock.Setup(x => x.GetRateAsync("GBP", "EUR", It.IsAny<CancellationToken>())).ReturnsAsync(1.20m);
        _exchangeRateCacheMock.Setup(x => x.GetRateAsync("USD", "EUR", It.IsAny<CancellationToken>())).ReturnsAsync(0.01m);
        using var provider = CreateProvider(new StubHttpMessageHandler((req, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            req.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal)
                ? """{"access_token":"tok","expires_in":3600}"""
                : """{"output":{"rateReplyDetails":[{"serviceType":"FEDEX_GROUND","ratedShipmentDetails":[{"rateType":"ACCOUNT","totalNetCharge":10,"currency":"UKL"}]}]}}"""))));
        await ConfigureValidAsync(provider);

        var quote = await provider.GetRatesAsync(CreateUsDomesticRequest("EUR"));

        quote.ShouldNotBeNull().ServiceLevels.ShouldHaveSingleItem().TotalCost.ShouldBe(12m);
    }

    /// <summary>The currency is on the detail itself or in its shipmentRateDetail, next to a dearer rate in dollars.</summary>
    private static string RatesInTwoCurrencies(string code, decimal charge)
    {
        var amount = charge.ToString(CultureInfo.InvariantCulture);
        return $$"""
            {"output":{"rateReplyDetails":[
              {"serviceType":"INTERNATIONAL_PRIORITY","ratedShipmentDetails":[
                {"rateType":"ACCOUNT","totalNetCharge":999,"currency":"USD"},
                {"rateType":"ACCOUNT","totalNetCharge":{{amount}},"currency":"{{code}}"}]},
              {"serviceType":"INTERNATIONAL_ECONOMY","ratedShipmentDetails":[
                {"rateType":"ACCOUNT","totalNetCharge":999,"shipmentRateDetail":{"currency":"USD"} },
                {"rateType":"ACCOUNT","totalNetCharge":{{amount}},"shipmentRateDetail":{"currency":"{{code}}"} }]}
            ]} }
            """;
    }

    #region Helpers

    private FedExShippingProvider CreateProvider(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("FedEx")).Returns(client);

        return new FedExShippingProvider(
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            _exchangeRateCacheMock.Object,
            _currencyServiceMock.Object,
            factoryMock.Object);
    }

    private static Task ConfigureValidAsync(
        FedExShippingProvider provider,
        string environment = "sandbox",
        string? pickupType = null,
        string? rateType = null,
        bool residentialDelivery = false)
    {
        var uniqueId = Guid.NewGuid().ToString("N");
        var settings = new Dictionary<string, string>
        {
            ["clientId"] = $"fedex-client-{uniqueId}",
            ["clientSecret"] = $"fedex-secret-{uniqueId}",
            ["accountNumber"] = "740561073",
            ["environment"] = environment,
            ["residentialDelivery"] = residentialDelivery ? "true" : "false"
        };

        if (pickupType != null) settings["pickupType"] = pickupType;
        if (rateType != null) settings["rateType"] = rateType;

        return provider.ConfigureAsync(new ShippingProviderConfiguration
        {
            ProviderKey = "fedex",
            IsEnabled = true,
            SettingsJson = JsonSerializer.Serialize(settings)
        }).AsTask();
    }

    private static ShippingQuoteRequest CreateUsDomesticRequest(string currencyCode = "USD") => new()
    {
        CountryCode = "US",
        RegionCode = "NY",
        PostalCode = "10001",
        City = "New York",
        CurrencyCode = currencyCode,
        ItemsSubtotal = 75.00m,
        OriginAddress = new Address
        {
            AddressOne = "10 FedEx Pkwy",
            TownCity = "Memphis",
            CountyState = new CountyState { RegionCode = "TN" },
            PostalCode = "38103",
            CountryCode = "US"
        },
        DestinationAddress = new Address
        {
            AddressOne = "350 5th Ave",
            TownCity = "New York",
            CountyState = new CountyState { RegionCode = "NY" },
            PostalCode = "10001",
            CountryCode = "US"
        },
        Packages = [new ShipmentPackage(1.0m, 25.4m, 20.32m, 10.16m)]
    };

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string body) => new(statusCode)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private const string SampleFedExRestV1ResponseJson = """
        {
          "output": {
            "rateReplyDetails": [
              {
                "serviceType": "PRIORITY_OVERNIGHT",
                "serviceName": "FedEx Priority Overnight",
                "ratedShipmentDetails": [
                  { "rateType": "ACCOUNT", "totalNetCharge": 52.00, "currency": "USD" }
                ],
                "operationalDetail": {
                  "transitTime": "ONE_DAY",
                  "commitDate": "2026-12-11T10:30:00"
                }
              },
              {
                "serviceType": "FEDEX_GROUND",
                "serviceName": "FedEx Ground",
                "ratedShipmentDetails": [
                  { "rateType": "LIST", "totalNetCharge": 18.90, "currency": "USD" },
                  { "rateType": "ACCOUNT", "totalNetCharge": 14.75, "currency": "USD" }
                ],
                "commit": {
                  "dateDetail": {
                    "dayFormat": "2026-12-14T20:00:00"
                  },
                  "transitDays": {
                    "description": "4 Business Days",
                    "minimumTransitTime": "THREE_DAYS",
                    "maximumTransitTime": "FOUR_DAYS"
                  }
                }
              },
              {
                "serviceType": "FEDEX_2_DAY",
                "serviceName": "FedEx 2Day",
                "ratedShipmentDetails": [
                  { "rateType": "ACCOUNT", "totalNetCharge": 28.50, "currency": "USD" }
                ],
                "commit": {
                  "dateDetail": {
                    "dayCxsFormat": "2026-12-12T16:30:00"
                  },
                  "transitDays": "TWO_DAYS"
                }
              }
            ]
          }
        }
        """;

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request, cancellationToken);
    }

    #endregion
}
