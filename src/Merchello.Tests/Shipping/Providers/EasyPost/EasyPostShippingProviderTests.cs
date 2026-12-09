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
using Merchello.Core.Shipping.Providers.EasyPost;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shipping.Providers.EasyPost;

public class EasyPostShippingProviderTests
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

    public EasyPostShippingProviderTests()
    {
        _currencyServiceMock
            .Setup(c => c.Round(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amount, string _) => Math.Round(amount, 2, MidpointRounding.AwayFromZero));
    }

    #region Metadata & Configuration Fields

    [Fact]
    public async Task Metadata_And_ServiceTypes_MatchExpectedContract()
    {
        using var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));

        var metadata = provider.Metadata;
        metadata.Key.ShouldBe("easypost");
        metadata.Key.ShouldNotContain(":");
        metadata.DisplayName.ShouldBe("EasyPost");
        metadata.IconSvg.ShouldBe(ProviderBrandLogoCatalog.EasyPost);
        metadata.SupportsRealTimeRates.ShouldBeTrue();
        metadata.SupportsInternational.ShouldBeTrue();
        metadata.RequiresFullAddress.ShouldBeTrue();
        metadata.RatesIncludeTax.ShouldBeFalse();
        metadata.SetupInstructions.ShouldNotBeNullOrWhiteSpace();
        metadata.ConfigCapabilities.HasLocationBasedCosts.ShouldBeFalse();
        metadata.ConfigCapabilities.HasWeightTiers.ShouldBeFalse();
        metadata.ConfigCapabilities.UsesLiveRates.ShouldBeTrue();
        metadata.ConfigCapabilities.RequiresGlobalConfig.ShouldBeTrue();

        var serviceTypes = await provider.GetSupportedServiceTypesAsync();
        serviceTypes.ShouldNotBeEmpty();
        serviceTypes.All(s => s.ProviderKey == "easypost").ShouldBeTrue();

        var available = await provider.GetAvailableServicesAsync("US", "94107", "US", "10001");
        available.ShouldNotBeNull();
        available.Count.ShouldBe(serviceTypes.Count);

        var methodFields = (await provider.GetMethodConfigFieldsAsync()).ToList();
        methodFields.Select(f => f.Key).ShouldContain("name");
        methodFields.Select(f => f.Key).ShouldContain("markup");
    }

    [Fact]
    public async Task GetConfigurationFieldsAsync_UsesOnlyModalSupportedTypes_AndMarksApiKeySensitive()
    {
        using var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));

        var fields = (await provider.GetConfigurationFieldsAsync()).ToList();

        fields.ShouldNotBeEmpty();
        foreach (var field in fields)
        {
            SupportedModalFieldTypes.ShouldContain(field.FieldType);
        }

        var apiKey = fields.Single(f => f.Key == "apiKey");
        apiKey.FieldType.ShouldBe(ConfigurationFieldType.Password);
        apiKey.IsSensitive.ShouldBeTrue();
        apiKey.IsRequired.ShouldBeTrue();

        var rateType = fields.Single(f => f.Key == "rateType");
        rateType.FieldType.ShouldBe(ConfigurationFieldType.Select);
        rateType.DefaultValue.ShouldBe("rate");

        var carrierAccounts = fields.Single(f => f.Key == "carrierAccountIds");
        carrierAccounts.FieldType.ShouldBe(ConfigurationFieldType.Text);
        carrierAccounts.IsRequired.ShouldBeFalse();

        var residential = fields.Single(f => f.Key == "residentialDelivery");
        residential.FieldType.ShouldBe(ConfigurationFieldType.Checkbox);
        residential.DefaultValue.ShouldBe("false");
    }

    #endregion

    #region ConfigureAsync & IsAvailableFor

    [Fact]
    public async Task ConfigureAsync_HandlesNullInvalidAndMissingCredentials_WithoutThrowing()
    {
        using var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var request = CreateValidRequest();

        provider.IsAvailableFor(request).ShouldBeFalse();

        await provider.ConfigureAsync(null);
        provider.IsAvailableFor(request).ShouldBeFalse();

        await Should.NotThrowAsync(async () =>
            await provider.ConfigureAsync(new ShippingProviderConfiguration
            {
                ProviderKey = "easypost",
                SettingsJson = "{ broken-json"
            }));
        provider.IsAvailableFor(request).ShouldBeFalse();

        await provider.ConfigureAsync(new ShippingProviderConfiguration
        {
            ProviderKey = "easypost",
            SettingsJson = """{"rateType":"list_rate"}"""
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
            Packages = [new ShipmentPackage(1.25m)]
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

    #region Single-Parcel (/shipments), Multi-Parcel (/orders), Units, Carrier Accounts, Rate Types

    [Fact]
    public async Task GetRatesAsync_SingleParcel_PostsToShipmentsWithOzInchesBasicAuthAndCarrierAccounts()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedRequest = req;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleShipmentResponseJson, Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(handler);
        using var provider = CreateProviderWithSharedClient(httpClient);
        await ConfigureValidAsync(provider, rateType: "rate", carrierAccountIds: "ca_111, ca_222");

        var request = new ShippingQuoteRequest
        {
            CountryCode = "US",
            RegionCode = "NY",
            PostalCode = "10001",
            City = "New York",
            CurrencyCode = "USD",
            OriginAddress = new Address
            {
                AddressOne = "417 Montgomery St",
                TownCity = "San Francisco",
                CountyState = new CountyState { RegionCode = "CA" },
                PostalCode = "94104",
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
            Packages = [new ShipmentPackage(1.0m, 25.4m, 12.7m, 5.08m)]
        };

        var quote = await provider.GetRatesAsync(request);

        // Verify endpoint & per-request Basic Auth (base64("apiKey:"))
        capturedRequest.ShouldNotBeNull();
        capturedRequest.Method.ShouldBe(HttpMethod.Post);
        capturedRequest.RequestUri!.ToString().ShouldBe("https://api.easypost.com/v2/shipments");
        capturedRequest.Headers.Authorization.ShouldNotBeNull();
        capturedRequest.Headers.Authorization.Scheme.ShouldBe("Basic");
        capturedRequest.Headers.Authorization.Parameter
            .ShouldBe(Convert.ToBase64String(Encoding.UTF8.GetBytes("EZTK_test_key_123:")));
        httpClient.DefaultRequestHeaders.Authorization.ShouldBeNull();

        // Verify JSON payload: oz & inches + carrier_accounts (string array per EasyPost API v2 /v2/shipments) + options.currency
        using var doc = JsonDocument.Parse(capturedBody!);
        var shipment = doc.RootElement.GetProperty("shipment");
        var parcel = shipment.GetProperty("parcel");
        parcel.GetProperty("weight").GetDecimal().ShouldBe(35.27m);
        parcel.GetProperty("length").GetDecimal().ShouldBe(10.0m);
        parcel.GetProperty("width").GetDecimal().ShouldBe(5.0m);
        parcel.GetProperty("height").GetDecimal().ShouldBe(2.0m);
        shipment.GetProperty("options").GetProperty("currency").GetString().ShouldBe("USD");

        var accounts = shipment.GetProperty("carrier_accounts");
        accounts.GetArrayLength().ShouldBe(2);
        accounts[0].GetString().ShouldBe("ca_111");
        accounts[1].GetString().ShouldBe("ca_222");

        // Verify parsed rates sorted ascending
        quote.ShouldNotBeNull();
        quote.ProviderKey.ShouldBe("easypost");
        quote.ProviderName.ShouldBe("EasyPost");
        quote.Metadata.ShouldNotBeNull();
        quote.Errors.ShouldBeEmpty();
        quote.ServiceLevels.Count.ShouldBe(2);

        var levels = quote.ServiceLevels.ToList();
        levels[0].ServiceCode.ShouldBe("USPS:Priority");
        levels[0].ServiceName.ShouldBe("USPS Priority");
        levels[0].TotalCost.ShouldBe(8.95m);
        levels[0].CurrencyCode.ShouldBe("USD");
        levels[0].TransitTime.ShouldBe(TimeSpan.FromDays(3));
        levels[0].EstimatedDeliveryDate.ShouldBe(new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc));
        levels[0].ExtendedProperties.ShouldNotBeNull();
        levels[0].ExtendedProperties!["rateId"].ShouldBe("rate_usps_1");
        levels[0].ExtendedProperties!["carrier"].ShouldBe("USPS");
        levels[0].ExtendedProperties!["trackingUrlTemplate"].ShouldContain("usps.com");

        levels[1].ServiceCode.ShouldBe("UPS:NextDayAir");
        levels[1].ServiceName.ShouldBe("UPS Next Day Air");
        levels[1].TotalCost.ShouldBe(34.25m);
        levels[1].TransitTime.ShouldBe(TimeSpan.FromDays(1)); // Falls back to est_delivery_days
        levels[1].ExtendedProperties!["trackingUrlTemplate"].ShouldContain("ups.com");

        // Verify SelectionKey round-trip with colon inside ServiceCode!
        var selectionKey = SelectionKeyExtensions.ForDynamicProvider(quote.ProviderKey, levels[0].ServiceCode);
        selectionKey.ShouldBe("dyn:easypost:USPS:Priority");
        SelectionKeyExtensions.TryParse(selectionKey, out var optionId, out var providerKey, out var serviceCode).ShouldBeTrue();
        optionId.ShouldBeNull();
        providerKey.ShouldBe("easypost");
        serviceCode.ShouldBe("USPS:Priority");
    }

    [Fact]
    public async Task GetRatesAsync_MultiParcel_PostsToOrdersAndReadsCombinedRates()
    {
        Uri? capturedUri = null;
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleShipmentResponseJson, Encoding.UTF8, "application/json")
            };
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var request = new ShippingQuoteRequest
        {
            CountryCode = "US",
            RegionCode = "NY",
            PostalCode = "10001",
            City = "New York",
            DestinationAddress = null,
            CurrencyCode = "USD",
            OriginAddress = new Address
            {
                TownCity = "Austin",
                CountyState = new CountyState { RegionCode = "TX" },
                PostalCode = "78701",
                CountryCode = "US"
            },
            Packages =
            [
                new ShipmentPackage(1.0m, 25.4m, 25.4m, 12.7m),
                new ShipmentPackage(0.5m) // No dimensions -> omitted
            ]
        };

        var quote = await provider.GetRatesAsync(request);

        capturedUri!.ToString().ShouldBe("https://api.easypost.com/v2/orders");

        using var doc = JsonDocument.Parse(capturedBody!);
        var order = doc.RootElement.GetProperty("order");
        order.TryGetProperty("carrier_accounts", out _).ShouldBeFalse();

        var toAddress = order.GetProperty("to_address");
        toAddress.GetProperty("country").GetString().ShouldBe("US");
        toAddress.GetProperty("state").GetString().ShouldBe("NY");
        toAddress.GetProperty("zip").GetString().ShouldBe("10001");
        toAddress.GetProperty("city").GetString().ShouldBe("New York");

        var shipments = order.GetProperty("shipments");
        shipments.GetArrayLength().ShouldBe(2);
        shipments[0].GetProperty("parcel").GetProperty("weight").GetDecimal().ShouldBe(35.27m);
        shipments[0].GetProperty("parcel").GetProperty("length").GetDecimal().ShouldBe(10.0m);

        var secondParcel = shipments[1].GetProperty("parcel");
        secondParcel.GetProperty("weight").GetDecimal().ShouldBe(17.64m);
        secondParcel.TryGetProperty("length", out _).ShouldBeFalse();

        quote.ShouldNotBeNull();
        quote.ServiceLevels.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("rate", "8.95", "34.25")]
    [InlineData("list_rate", "10.50", "34.25")]   // UPS has no list_rate -> falls back to rate
    [InlineData("retail_rate", "12.99", "41.00")]
    public async Task GetRatesAsync_RespectsConfiguredRateTypeWithFallbackToRate(
        string rateType,
        string expectedUspsCostStr,
        string expectedUpsCostStr)
    {
        var expectedUspsCost = decimal.Parse(expectedUspsCostStr, CultureInfo.InvariantCulture);
        var expectedUpsCost = decimal.Parse(expectedUpsCostStr, CultureInfo.InvariantCulture);

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SampleShipmentResponseJson, Encoding.UTF8, "application/json")
        }));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider, rateType: rateType);

        var quote = await provider.GetRatesAsync(CreateValidRequest(currencyCode: "USD"));

        quote.ShouldNotBeNull();
        quote.ServiceLevels.Single(s => s.ServiceCode == "USPS:Priority").TotalCost.ShouldBe(expectedUspsCost);
        quote.ServiceLevels.Single(s => s.ServiceCode == "UPS:NextDayAir").TotalCost.ShouldBe(expectedUpsCost);
    }

    [Fact]
    public async Task GetRatesAsync_EmptyPackages_UsesFallbackWeightInOunces()
    {
        Uri? capturedUri = null;
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleShipmentResponseJson, Encoding.UTF8, "application/json")
            };
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var request = new ShippingQuoteRequest
        {
            CountryCode = "US",
            RegionCode = "NY",
            PostalCode = "10001",
            City = "New York",
            CurrencyCode = "USD",
            Packages = [],
            Items = [new ShippingQuoteItem { IsShippable = true, Quantity = 1, TotalWeightKg = 0.2m }]
        };

        var quote = await provider.GetRatesAsync(request);

        quote.ShouldNotBeNull();
        quote.Errors.ShouldBeEmpty();
        capturedUri!.ToString().ShouldBe("https://api.easypost.com/v2/shipments");

        using var doc = JsonDocument.Parse(capturedBody!);
        var parcel = doc.RootElement.GetProperty("shipment").GetProperty("parcel");
        parcel.GetProperty("weight").GetDecimal().ShouldBe(17.64m); // Fallback 0.5kg -> 17.64oz
        parcel.TryGetProperty("length", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task GetRatesAsync_DeduplicatesDuplicateCarrierServicesKeepsCheapestAndSetsResidentialFlag()
    {
        string? capturedBody = null;
        const string duplicateRatesJson = """
            {
              "id": "shp_dup",
              "rates": [
                {
                  "id": "rate_expensive",
                  "carrier": "USPS",
                  "carrier_account_id": "ca_retail",
                  "service": "Priority",
                  "rate": "12.50",
                  "currency": "USD",
                  "delivery_date_guaranteed": false
                },
                {
                  "id": "rate_cheaper",
                  "carrier": "USPS",
                  "carrier_account_id": "ca_negotiated",
                  "service": "Priority",
                  "rate": "8.40",
                  "currency": "USD",
                  "delivery_date_guaranteed": true
                }
              ]
            }
            """;

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(duplicateRatesJson, Encoding.UTF8, "application/json")
            };
        });

        using var provider = CreateProvider(handler);
        await provider.ConfigureAsync(new ShippingProviderConfiguration
        {
            ProviderKey = "easypost",
            IsEnabled = true,
            SettingsJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["apiKey"] = "EZTK_test_key_123",
                ["residentialDelivery"] = "true"
            })
        });

        var quote = await provider.GetRatesAsync(CreateValidRequest());

        using var doc = JsonDocument.Parse(capturedBody!);
        doc.RootElement.GetProperty("shipment").GetProperty("to_address").GetProperty("residential").GetBoolean().ShouldBeTrue();

        quote.ShouldNotBeNull();
        quote.ServiceLevels.Count.ShouldBe(1);
        var level = quote.ServiceLevels.Single();
        level.TotalCost.ShouldBe(8.40m);
        level.ExtendedProperties!["rateId"].ShouldBe("rate_cheaper");
        level.ExtendedProperties!["carrierAccountId"].ShouldBe("ca_negotiated");
        level.ExtendedProperties!["deliveryDateGuaranteed"].ShouldBe("true");
    }

    [Fact]
    public async Task GetRatesAsync_MultiParcelOrderWithNoRates_SurfacesNestedShipmentMessages()
    {
        const string orderWithNestedMessagesJson = """
            {
              "id": "order_123",
              "rates": [],
              "messages": [],
              "shipments": [
                {
                  "id": "shp_1",
                  "messages": [
                    { "carrier": "UPS", "type": "rate_error", "message": "Invalid destination postal code" }
                  ]
                }
              ]
            }
            """;

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(orderWithNestedMessagesJson, Encoding.UTF8, "application/json")
        }));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var request = new ShippingQuoteRequest
        {
            CountryCode = "US",
            RegionCode = "NY",
            PostalCode = "10001",
            City = "New York",
            CurrencyCode = "USD",
            OriginAddress = new Address
            {
                AddressOne = "417 Montgomery St",
                TownCity = "San Francisco",
                CountyState = new CountyState { RegionCode = "CA" },
                PostalCode = "94104",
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
            Packages = [new ShipmentPackage(1m), new ShipmentPackage(2m)]
        };

        var quote = await provider.GetRatesAsync(request);

        quote.ShouldNotBeNull();
        quote.ServiceLevels.ShouldBeEmpty();
        quote.Errors.ShouldContain("UPS: Invalid destination postal code");
    }

    #endregion

    #region Currency Conversion & Fail-Closed Behavior

    [Fact]
    public async Task GetRatesAsync_ConvertsCurrencyUsingRateTierCurrencyAndFailsClosedWhenMissing()
    {
        const string multiCurrencyJson = """
            {
              "id": "shp_1",
              "rates": [
                {
                  "id": "rate_1",
                  "carrier": "USPS",
                  "service": "Priority",
                  "rate": "10.00",
                  "currency": "USD",
                  "retail_rate": "12.00",
                  "retail_currency": "USD"
                },
                {
                  "id": "rate_2",
                  "carrier": "CanadaPost",
                  "service": "ExpeditedParcel",
                  "rate": "20.00",
                  "currency": "CAD",
                  "retail_rate": "25.00",
                  "retail_currency": "CAD"
                },
                {
                  "id": "rate_3",
                  "carrier": "CanadaPost",
                  "service": "Xpresspost",
                  "rate": "30.00",
                  "currency": "CAD",
                  "retail_rate": "35.00",
                  "retail_currency": "CAD"
                }
              ]
            }
            """;

        _exchangeRateCacheMock
            .Setup(x => x.GetRateAsync("USD", "GBP", It.IsAny<CancellationToken>()))
            .ReturnsAsync(0.80m);
        _exchangeRateCacheMock
            .Setup(x => x.GetRateAsync("CAD", "GBP", It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(multiCurrencyJson, Encoding.UTF8, "application/json")
        }));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider, rateType: "retail_rate");

        var quote = await provider.GetRatesAsync(CreateValidRequest(currencyCode: "GBP"));

        quote.ShouldNotBeNull();
        quote.ServiceLevels.Count.ShouldBe(1);
        quote.ServiceLevels.Single().ServiceCode.ShouldBe("USPS:Priority");
        quote.ServiceLevels.Single().TotalCost.ShouldBe(9.60m); // 12.00 * 0.80
        quote.ServiceLevels.Single().CurrencyCode.ShouldBe("GBP");

        // Fail-closed: both CAD rates omitted, single error recorded
        quote.Errors.Count.ShouldBe(1);
        quote.Errors.Single().ShouldContain("CAD");
        quote.Errors.Single().ShouldContain("GBP");

        _exchangeRateCacheMock.Verify(
            x => x.GetRateAsync("CAD", "GBP", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    #endregion

    #region Error Responses & Warehouse Config

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":"SHIPMENT.INVALID_PARAMS","message":"Invalid shipment","errors":[{"field":"to_address","message":"is required"}]}}""")]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":{"code":"UNAUTHORIZED","message":"The API Key provided is invalid."}}""")]
    [InlineData(HttpStatusCode.InternalServerError, "Internal Server Error")]
    public async Task GetRatesAsync_HttpErrorResponses_ReturnErrorsWithoutThrowing(HttpStatusCode statusCode, string body)
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var quote = await provider.GetRatesAsync(CreateValidRequest());

        quote.ShouldNotBeNull();
        quote.ServiceLevels.ShouldBeEmpty();
        quote.Errors.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task GetRatesAsync_NetworkException_ReturnsErrorQuoteWithoutThrowing()
    {
        var handler = new StubHttpMessageHandler((_, _) => throw new HttpRequestException("DNS lookup failed"));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var quote = await provider.GetRatesAsync(CreateValidRequest());

        quote.ShouldNotBeNull();
        quote.ServiceLevels.ShouldBeEmpty();
        quote.Errors.ShouldContain(e => e.Contains("DNS lookup failed"));
    }

    [Fact]
    public async Task Dispose_DoesNotDisposeFactoryProvidedHttpClient()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SampleShipmentResponseJson, Encoding.UTF8, "application/json")
        }));

        using var sharedClient = new HttpClient(handler);
        var provider = CreateProviderWithSharedClient(sharedClient);
        await ConfigureValidAsync(provider);
        provider.Dispose();

        using var checkResponse = await sharedClient.GetAsync("https://example.com");
        checkResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetRatesForAllServicesAsync_AppliesMarkupExclusionsAndSorting()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SampleShipmentResponseJson, Encoding.UTF8, "application/json")
        }));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var warehouseConfig = new WarehouseProviderConfig
        {
            WarehouseId = Guid.NewGuid(),
            ProviderKey = "easypost",
            IsEnabled = true,
            DefaultMarkupPercent = 20m,
            ServiceMarkupsJson = """{"USPS:Priority": 10}""",
            ExcludedServiceTypesJson = """["UPS:NextDayAir"]"""
        };

        var quote = await provider.GetRatesForAllServicesAsync(CreateValidRequest(currencyCode: "USD"), warehouseConfig);

        quote.ShouldNotBeNull();
        quote.Metadata.ShouldNotBeNull();
        quote.ServiceLevels.Count.ShouldBe(1);
        var level = quote.ServiceLevels.Single();
        level.ServiceCode.ShouldBe("USPS:Priority");
        level.TotalCost.ShouldBe(9.85m); // 8.95 * 1.10 = 9.845 -> 9.85
    }

    [Fact]
    public async Task GetRatesForServicesAsync_FiltersAndAppliesOptionSettings()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SampleShipmentResponseJson, Encoding.UTF8, "application/json")
        }));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var optionId = Guid.NewGuid();
        var options = new List<ShippingOptionSnapshot>
        {
            new()
            {
                Id = optionId,
                Name = "Priority Mail",
                ProviderKey = "easypost",
                ServiceType = "USPS:Priority",
                ProviderSettings = """{"markup":"5"}"""
            }
        };

        var quote = await provider.GetRatesForServicesAsync(CreateValidRequest(currencyCode: "USD"), ["USPS:Priority"], options);

        quote.ShouldNotBeNull();
        quote.ServiceLevels.Count.ShouldBe(1);
        var level = quote.ServiceLevels.Single();
        level.ServiceCode.ShouldBe("USPS:Priority");
        level.ServiceName.ShouldBe("Priority Mail");
        level.TotalCost.ShouldBe(9.40m); // 8.95 * 1.05 = 9.3975 -> 9.40
        level.ExtendedProperties!["ShippingOptionId"].ShouldBe(optionId.ToString());
        level.ExtendedProperties["rateId"].ShouldBe("rate_usps_1");
    }

    #endregion

    #region Helpers

    private EasyPostShippingProvider CreateProvider(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler);
        return CreateProviderWithSharedClient(client);
    }

    private EasyPostShippingProvider CreateProviderWithSharedClient(HttpClient client)
    {
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("EasyPost")).Returns(client);

        return new EasyPostShippingProvider(
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            _exchangeRateCacheMock.Object,
            _currencyServiceMock.Object,
            factoryMock.Object);
    }

    private static Task ConfigureValidAsync(
        EasyPostShippingProvider provider,
        string rateType = "rate",
        string? carrierAccountIds = null)
    {
        var settings = new Dictionary<string, string>
        {
            ["apiKey"] = "EZTK_test_key_123",
            ["rateType"] = rateType
        };

        if (carrierAccountIds != null)
        {
            settings["carrierAccountIds"] = carrierAccountIds;
        }

        return provider.ConfigureAsync(new ShippingProviderConfiguration
        {
            ProviderKey = "easypost",
            IsEnabled = true,
            SettingsJson = JsonSerializer.Serialize(settings)
        }).AsTask();
    }

    private static ShippingQuoteRequest CreateValidRequest(string currencyCode = "USD") => new()
    {
        CountryCode = "US",
        RegionCode = "NY",
        PostalCode = "10001",
        City = "New York",
        CurrencyCode = currencyCode,
        OriginAddress = new Address
        {
            AddressOne = "417 Montgomery St",
            TownCity = "San Francisco",
            CountyState = new CountyState { RegionCode = "CA" },
            PostalCode = "94104",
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
        Packages = [new ShipmentPackage(1.0m, 25.4m, 12.7m, 5.08m)]
    };

    private const string SampleShipmentResponseJson = """
        {
          "id": "shp_123",
          "rates": [
            {
              "id": "rate_ups_1",
              "carrier": "UPS",
              "service": "NextDayAir",
              "rate": "34.25",
              "currency": "USD",
              "list_rate": null,
              "list_currency": null,
              "retail_rate": "41.00",
              "retail_currency": "USD",
              "delivery_days": null,
              "est_delivery_days": 1,
              "delivery_date": null
            },
            {
              "id": "rate_usps_1",
              "carrier": "USPS",
              "service": "Priority",
              "rate": "8.95",
              "currency": "USD",
              "list_rate": "10.50",
              "list_currency": "USD",
              "retail_rate": "12.99",
              "retail_currency": "USD",
              "delivery_days": 3,
              "est_delivery_days": 3,
              "delivery_date": "2026-12-10T00:00:00Z"
            }
          ]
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
