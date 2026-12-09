using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.DHL;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shipping.Providers.DHL;

public class DhlShippingProviderTests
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

    public DhlShippingProviderTests()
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
        metadata.Key.ShouldBe("dhl");
        metadata.Key.ShouldNotContain(":");
        metadata.DisplayName.ShouldBe("DHL Express");
        metadata.IconSvg.ShouldBe(ProviderBrandLogoCatalog.Dhl);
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
        serviceTypes.Count.ShouldBeGreaterThanOrEqualTo(8);
        serviceTypes.Select(s => s.Code).ShouldContain("P");
        serviceTypes.Select(s => s.Code).ShouldContain("U");
        serviceTypes.Select(s => s.Code).ShouldContain("N");
        serviceTypes.Select(s => s.Code).ShouldContain("K");
        serviceTypes.Select(s => s.Code).ShouldContain("T");
        serviceTypes.Select(s => s.Code).ShouldContain("Y");
        serviceTypes.Select(s => s.Code).ShouldContain("D");
        serviceTypes.Select(s => s.Code).ShouldContain("W");
        serviceTypes.All(s => s.ProviderKey == "dhl").ShouldBeTrue();

        var available = await provider.GetAvailableServicesAsync("GB", "SW1A 1AA", "US", "10001");
        available.ShouldNotBeNull();
        available.Count.ShouldBe(serviceTypes.Count);

        var methodFields = (await provider.GetMethodConfigFieldsAsync()).ToList();
        methodFields.Select(f => f.Key).ShouldContain("name");
        methodFields.Select(f => f.Key).ShouldContain("markup");
    }

    [Fact]
    public async Task GetConfigurationFieldsAsync_UsesOnlyModalSupportedTypes_AndMarksSecretSensitive()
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

        var apiSecret = fields.Single(f => f.Key == "apiSecret");
        apiSecret.FieldType.ShouldBe(ConfigurationFieldType.Password);
        apiSecret.IsSensitive.ShouldBeTrue();
        apiSecret.IsRequired.ShouldBeTrue();

        var accountNumber = fields.Single(f => f.Key == "accountNumber");
        accountNumber.FieldType.ShouldBe(ConfigurationFieldType.Text);
        accountNumber.IsRequired.ShouldBeTrue();

        var environment = fields.Single(f => f.Key == "environment");
        environment.FieldType.ShouldBe(ConfigurationFieldType.Select);
        environment.DefaultValue.ShouldBe("sandbox");

        var customs = fields.Single(f => f.Key == "isCustomsDeclarable");
        customs.FieldType.ShouldBe(ConfigurationFieldType.Checkbox);
        customs.DefaultValue.ShouldBe("false");

        var offset = fields.Single(f => f.Key == "plannedShippingDaysOffset");
        offset.FieldType.ShouldBe(ConfigurationFieldType.Select);
        offset.DefaultValue.ShouldBe("1");
    }

    #endregion

    #region ConfigureAsync & IsAvailableFor

    [Fact]
    public async Task ConfigureAsync_HandlesNullInvalidAndMissingCredentials_WithoutThrowing()
    {
        using var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var request = CreateValidRequest();

        // Unconfigured initially
        provider.IsAvailableFor(request).ShouldBeFalse();

        // Null configuration
        await provider.ConfigureAsync(null);
        provider.IsAvailableFor(request).ShouldBeFalse();

        // Malformed JSON never throws
        await Should.NotThrowAsync(async () =>
            await provider.ConfigureAsync(new ShippingProviderConfiguration
            {
                ProviderKey = "dhl",
                SettingsJson = "{ not-valid-json"
            }));
        provider.IsAvailableFor(request).ShouldBeFalse();

        // Missing required credential
        await provider.ConfigureAsync(new ShippingProviderConfiguration
        {
            ProviderKey = "dhl",
            SettingsJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["apiKey"] = "key-only"
            })
        });
        provider.IsAvailableFor(request).ShouldBeFalse();

        // Valid config makes provider available
        await ConfigureValidAsync(provider);
        provider.IsAvailableFor(request).ShouldBeTrue();

        // Reconfiguring with null clears client
        await provider.ConfigureAsync(null);
        provider.IsAvailableFor(request).ShouldBeFalse();
    }

    [Fact]
    public async Task IsAvailableFor_EnforcesEstimateModeAndWeightRules()
    {
        using var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        await ConfigureValidAsync(provider);

        // Estimate mode rejected
        provider.IsAvailableFor(new ShippingQuoteRequest
        {
            CountryCode = "US",
            IsEstimateMode = true,
            Packages = [new ShipmentPackage(1.5m)]
        }).ShouldBeFalse();

        // Packages-only accepted (warehouse-level quotes)
        provider.IsAvailableFor(new ShippingQuoteRequest
        {
            CountryCode = "US",
            IsEstimateMode = false,
            Items = [],
            Packages = [new ShipmentPackage(2.0m)]
        }).ShouldBeTrue();

        // Items with weight accepted
        provider.IsAvailableFor(new ShippingQuoteRequest
        {
            CountryCode = "US",
            IsEstimateMode = false,
            Items = [new ShippingQuoteItem { IsShippable = true, Quantity = 1, TotalWeightKg = 0.8m }],
            Packages = []
        }).ShouldBeTrue();

        // Zero weight rejected
        provider.IsAvailableFor(new ShippingQuoteRequest
        {
            CountryCode = "US",
            IsEstimateMode = false,
            Items = [new ShippingQuoteItem { IsShippable = true, Quantity = 1, TotalWeightKg = 0m }],
            Packages = [new ShipmentPackage(0m)]
        }).ShouldBeFalse();

        // Non-shippable only rejected
        provider.IsAvailableFor(new ShippingQuoteRequest
        {
            CountryCode = "US",
            IsEstimateMode = false,
            Items = [new ShippingQuoteItem { IsShippable = false, Quantity = 1, TotalWeightKg = 5m }],
            Packages = []
        }).ShouldBeFalse();
    }

    #endregion

    #region Request Payload, Auth, and Response Parsing

    [Fact]
    public async Task GetRatesAsync_SendsBasicAuthMetricPayloadAndParsesProducts()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedRequest = req;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleSuccessResponseJson, Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(handler);
        using var provider = CreateProviderWithSharedClient(httpClient);
        await ConfigureValidAsync(provider, environment: "production", isCustomsDeclarable: true, offsetDays: "2");

        var request = new ShippingQuoteRequest
        {
            CountryCode = "US",
            PostalCode = "10001",
            City = "New York",
            CurrencyCode = "USD",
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
                PostalCode = "10001",
                CountryCode = "US"
            },
            Packages =
            [
                new ShipmentPackage(2.25m, 30m, 20m, 15m),
                new ShipmentPackage(0.05m) // Missing dimensions -> default 10x10x10; weight clamped to 0.1
            ]
        };

        var quote = await provider.GetRatesAsync(request);

        // Verify HTTP endpoint & per-request Basic auth (DefaultRequestHeaders untouched)
        capturedRequest.ShouldNotBeNull();
        capturedRequest.Method.ShouldBe(HttpMethod.Post);
        capturedRequest.RequestUri!.ToString().ShouldBe("https://express.api.dhl.com/mydhlapi/rates");
        capturedRequest.Headers.Authorization.ShouldNotBeNull();
        capturedRequest.Headers.Authorization.Scheme.ShouldBe("Basic");
        var expectedAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes("dhl-api-key:dhl-api-secret"));
        capturedRequest.Headers.Authorization.Parameter.ShouldBe(expectedAuth);
        httpClient.DefaultRequestHeaders.Authorization.ShouldBeNull();

        // Verify request JSON payload
        capturedBody.ShouldNotBeNullOrWhiteSpace();
        using var payloadDoc = JsonDocument.Parse(capturedBody);
        var root = payloadDoc.RootElement;
        root.GetProperty("unitOfMeasurement").GetString().ShouldBe("metric");
        root.GetProperty("isCustomsDeclarable").GetBoolean().ShouldBeTrue();
        root.GetProperty("nextBusinessDay").GetBoolean().ShouldBeTrue();
        root.GetProperty("payerCountryCode").GetString().ShouldBe("GB");
        root.GetProperty("estimatedDeliveryDate").GetProperty("isRequested").GetBoolean().ShouldBeTrue();
        root.GetProperty("estimatedDeliveryDate").GetProperty("typeCode").GetString().ShouldBe("QDDC");
        root.GetProperty("monetaryAmount")[0].GetProperty("typeCode").GetString().ShouldBe("declaredValue");
        capturedRequest.Headers.Contains("Message-Reference").ShouldBeTrue();
        capturedRequest.Headers.Contains("Message-Reference-Date").ShouldBeTrue();
        capturedRequest.Headers.GetValues("Plugin-Name").Single().ShouldBe("Merchello");
        Regex.IsMatch(
            root.GetProperty("plannedShippingDateAndTime").GetString()!,
            @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2} GMT\+00:00$").ShouldBeTrue();

        var account = root.GetProperty("accounts")[0];
        account.GetProperty("typeCode").GetString().ShouldBe("shipper");
        account.GetProperty("number").GetString().ShouldBe("123456789");

        var shipper = root.GetProperty("customerDetails").GetProperty("shipperDetails");
        shipper.GetProperty("postalCode").GetString().ShouldBe("SW1A 1AA");
        shipper.GetProperty("cityName").GetString().ShouldBe("London");
        shipper.GetProperty("countryCode").GetString().ShouldBe("GB");
        shipper.GetProperty("addressLine1").GetString().ShouldBe("10 Warehouse Way");

        var receiver = root.GetProperty("customerDetails").GetProperty("receiverDetails");
        receiver.GetProperty("postalCode").GetString().ShouldBe("10001");
        receiver.GetProperty("cityName").GetString().ShouldBe("New York");
        receiver.GetProperty("countryCode").GetString().ShouldBe("US");
        receiver.GetProperty("addressLine1").GetString().ShouldBe("350 5th Ave");

        var packages = root.GetProperty("packages");
        packages.GetArrayLength().ShouldBe(2);
        packages[0].GetProperty("weight").GetDecimal().ShouldBe(2.25m);
        packages[0].GetProperty("dimensions").GetProperty("length").GetDecimal().ShouldBe(30m);
        packages[0].GetProperty("dimensions").GetProperty("width").GetDecimal().ShouldBe(20m);
        packages[0].GetProperty("dimensions").GetProperty("height").GetDecimal().ShouldBe(15m);

        packages[1].GetProperty("weight").GetDecimal().ShouldBe(0.1m);
        packages[1].GetProperty("dimensions").GetProperty("length").GetDecimal().ShouldBe(10m);
        packages[1].GetProperty("dimensions").GetProperty("width").GetDecimal().ShouldBe(10m);
        packages[1].GetProperty("dimensions").GetProperty("height").GetDecimal().ShouldBe(10m);

        // Verify parsed quote & sorted service levels
        quote.ShouldNotBeNull();
        quote.ProviderKey.ShouldBe("dhl");
        quote.ProviderName.ShouldBe("DHL Express");
        quote.Metadata.ShouldNotBeNull();
        quote.Errors.ShouldBeEmpty();
        quote.ServiceLevels.Count.ShouldBe(2);

        var levels = quote.ServiceLevels.ToList();
        levels[0].ServiceCode.ShouldBe("P");
        levels[0].ServiceName.ShouldBe("DHL Express Worldwide");
        levels[0].TotalCost.ShouldBe(42.50m);
        levels[0].CurrencyCode.ShouldBe("USD");
        levels[0].TransitTime.ShouldBe(TimeSpan.FromDays(3));
        levels[0].EstimatedDeliveryDate.ShouldBe(new DateTime(2026, 12, 10, 23, 59, 0));
        levels[0].ExtendedProperties!["trackingUrlTemplate"]
            .ShouldBe("https://www.dhl.com/en/express/tracking.html?AWB={trackingNumber}");

        levels[1].ServiceCode.ShouldBe("T");
        levels[1].ServiceName.ShouldBe("DHL Express 12:00");
        levels[1].TotalCost.ShouldBe(68.00m);
        levels[1].TransitTime.ShouldBe(TimeSpan.FromDays(2));

        // Verify SelectionKey round-trip
        var selectionKey = SelectionKeyExtensions.ForDynamicProvider(quote.ProviderKey, levels[0].ServiceCode);
        SelectionKeyExtensions.TryParse(selectionKey, out var optionId, out var providerKey, out var serviceCode).ShouldBeTrue();
        optionId.ShouldBeNull();
        providerKey.ShouldBe("dhl");
        serviceCode.ShouldBe("P");
    }

    [Fact]
    public async Task GetRatesAsync_UsesSandboxUrl_FallbackWeightAndNullDestinationAddress()
    {
        Uri? capturedUri = null;
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleSuccessResponseJson, Encoding.UTF8, "application/json")
            };
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider, environment: "sandbox");

        var request = new ShippingQuoteRequest
        {
            CountryCode = "DE",
            PostalCode = "10115",
            City = "Berlin",
            DestinationAddress = null,
            CurrencyCode = "USD",
            Packages = [],
            Items = [new ShippingQuoteItem { IsShippable = true, Quantity = 1, TotalWeightKg = 0.2m }]
        };

        var quote = await provider.GetRatesAsync(request);

        quote.ShouldNotBeNull();
        quote.Errors.ShouldBeEmpty();
        capturedUri!.ToString().ShouldBe("https://express.api.dhl.com/mydhlapi/test/rates");

        using var payloadDoc = JsonDocument.Parse(capturedBody!);
        var receiver = payloadDoc.RootElement.GetProperty("customerDetails").GetProperty("receiverDetails");
        receiver.GetProperty("countryCode").GetString().ShouldBe("DE");
        receiver.GetProperty("postalCode").GetString().ShouldBe("10115");
        receiver.GetProperty("cityName").GetString().ShouldBe("Berlin");

        var pkg = payloadDoc.RootElement.GetProperty("packages")[0];
        pkg.GetProperty("weight").GetDecimal().ShouldBe(0.5m); // Fallback minimum 0.5kg
        pkg.GetProperty("dimensions").GetProperty("length").GetDecimal().ShouldBe(10m);
    }

    [Fact]
    public async Task GetRatesAsync_DomesticRouteForcesCustomsDeclarableFalse_AndDeductsSttxaTaxFromTotal()
    {
        string? capturedBody = null;
        const string responseWithTaxBreakdown = """
            {
              "products": [
                {
                  "productName": "EXPRESS DOMESTIC",
                  "productCode": "N",
                  "totalPrice": [
                    { "currencyType": "BILLC", "priceCurrency": "GBP", "price": 24.00 }
                  ],
                  "totalPriceBreakdown": [
                    {
                      "currencyType": "BILLC",
                      "priceCurrency": "GBP",
                      "priceBreakdown": [
                        { "typeCode": "SPRQT", "price": 20.00 },
                        { "typeCode": "STTXA", "price": 4.00 }
                      ]
                    }
                  ]
                }
              ]
            }
            """;

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseWithTaxBreakdown, Encoding.UTF8, "application/json")
            };
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider, isCustomsDeclarable: true);

        var domesticRequest = new ShippingQuoteRequest
        {
            CountryCode = "GB",
            PostalCode = "EC1A 1BB",
            City = "London",
            CurrencyCode = "GBP",
            ItemsSubtotal = 120m,
            OriginAddress = new Address
            {
                AddressOne = "10 Warehouse Way",
                AddressTwo = "Unit 4",
                TownCity = "Manchester",
                PostalCode = "M1 1AE",
                CountryCode = "GB"
            },
            DestinationAddress = new Address
            {
                AddressOne = "1 Fleet Street",
                AddressTwo = "Floor 2",
                TownCity = "London",
                PostalCode = "EC1A 1BB",
                CountryCode = "GB"
            },
            Packages = [new ShipmentPackage(1.0m, 20m, 15m, 10m)]
        };

        var quote = await provider.GetRatesAsync(domesticRequest);

        using var payloadDoc = JsonDocument.Parse(capturedBody!);
        var root = payloadDoc.RootElement;
        root.GetProperty("isCustomsDeclarable").GetBoolean().ShouldBeFalse();
        root.TryGetProperty("monetaryAmount", out _).ShouldBeFalse();
        root.GetProperty("customerDetails").GetProperty("shipperDetails").GetProperty("addressLine2").GetString().ShouldBe("Unit 4");
        root.GetProperty("customerDetails").GetProperty("receiverDetails").GetProperty("addressLine2").GetString().ShouldBe("Floor 2");

        quote.ShouldNotBeNull();
        quote.ServiceLevels.Single().ServiceCode.ShouldBe("N");
        // STTXA (4.00 VAT) deducted from 24.00 gross total -> 20.00 net tax-exclusive
        quote.ServiceLevels.Single().TotalCost.ShouldBe(20.00m);
    }

    #endregion

    #region Currency Conversion & Fail-Closed Behavior

    [Fact]
    public async Task GetRatesAsync_ConvertsCurrencyAndMemoizesLookup()
    {
        const string eurResponse = """
            {
              "products": [
                {
                  "productCode": "P",
                  "productName": "EXPRESS WORLDWIDE",
                  "totalPrice": [{ "currencyType": "BILLC", "priceCurrency": "EUR", "price": 20.00 }]
                },
                {
                  "productCode": "K",
                  "productName": "EXPRESS 9:00",
                  "totalPrice": [{ "currencyType": "BILLC", "priceCurrency": "EUR", "price": 35.00 }]
                }
              ]
            }
            """;

        _exchangeRateCacheMock
            .Setup(x => x.GetRateAsync("EUR", "GBP", It.IsAny<CancellationToken>()))
            .ReturnsAsync(0.85m);

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(eurResponse, Encoding.UTF8, "application/json")
        }));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var request = CreateValidRequest(currencyCode: "GBP");
        var quote = await provider.GetRatesAsync(request);

        quote.ShouldNotBeNull();
        quote.Errors.ShouldBeEmpty();
        quote.ServiceLevels.Count.ShouldBe(2);
        var levels = quote.ServiceLevels.ToList();
        levels[0].TotalCost.ShouldBe(17.00m);
        levels[0].CurrencyCode.ShouldBe("GBP");
        levels[1].TotalCost.ShouldBe(29.75m);

        // Memoized: EUR -> GBP looked up once across 2 products
        _exchangeRateCacheMock.Verify(
            x => x.GetRateAsync("EUR", "GBP", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetRatesAsync_FailsClosedAndDeduplicatesErrorsWhenExchangeRateMissing()
    {
        const string mixedCurrencyResponse = """
            {
              "products": [
                {
                  "productCode": "P",
                  "productName": "EXPRESS WORLDWIDE",
                  "totalPrice": [{ "currencyType": "BILLC", "priceCurrency": "EUR", "price": 20.00 }]
                },
                {
                  "productCode": "K",
                  "productName": "EXPRESS 9:00",
                  "totalPrice": [{ "currencyType": "BILLC", "priceCurrency": "EUR", "price": 40.00 }]
                },
                {
                  "productCode": "N",
                  "productName": "EXPRESS DOMESTIC",
                  "totalPrice": [{ "currencyType": "BILLC", "priceCurrency": "GBP", "price": 15.00 }]
                }
              ]
            }
            """;

        _exchangeRateCacheMock
            .Setup(x => x.GetRateAsync("EUR", "GBP", It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(mixedCurrencyResponse, Encoding.UTF8, "application/json")
        }));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var quote = await provider.GetRatesAsync(CreateValidRequest(currencyCode: "GBP"));

        quote.ShouldNotBeNull();
        quote.ServiceLevels.Count.ShouldBe(1);
        quote.ServiceLevels.Single().ServiceCode.ShouldBe("N");
        quote.Errors.Count.ShouldBe(1);
        quote.Errors.Single().ShouldContain("EUR");
        quote.Errors.Single().ShouldContain("GBP");
    }

    #endregion

    #region Error Handling & Factory HttpClient Lifetime

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"title":"Bad Request","detail":"Invalid postal code","additionalDetails":["postalCode must match country"]}""")]
    [InlineData(HttpStatusCode.Unauthorized, """{"title":"Unauthorized","message":"Invalid API credentials"}""")]
    [InlineData(HttpStatusCode.InternalServerError, "Upstream service unavailable")]
    public async Task GetRatesAsync_HttpErrorResponses_ReturnErrorsWithoutThrowing(HttpStatusCode statusCode, string responseBody)
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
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
        var handler = new StubHttpMessageHandler((_, _) => throw new HttpRequestException("Connection refused"));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var quote = await provider.GetRatesAsync(CreateValidRequest());

        quote.ShouldNotBeNull();
        quote.ServiceLevels.ShouldBeEmpty();
        quote.Errors.ShouldContain(e => e.Contains("Connection refused"));
    }

    [Fact]
    public async Task Dispose_DoesNotDisposeFactoryProvidedHttpClient()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SampleSuccessResponseJson, Encoding.UTF8, "application/json")
        }));

        using var sharedClient = new HttpClient(handler);
        var provider = CreateProviderWithSharedClient(sharedClient);
        await ConfigureValidAsync(provider);
        provider.Dispose();

        // Shared HttpClient must remain usable after provider disposal
        using var checkResponse = await sharedClient.GetAsync("https://example.com");
        checkResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    #endregion

    #region GetRatesForAllServicesAsync & GetRatesForServicesAsync

    [Fact]
    public async Task GetRatesForAllServicesAsync_AppliesWarehouseMarkupExclusionsAndSorting()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SampleThreeProductResponseJson, Encoding.UTF8, "application/json")
        }));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var warehouseConfig = new WarehouseProviderConfig
        {
            WarehouseId = Guid.NewGuid(),
            ProviderKey = "dhl",
            IsEnabled = true,
            DefaultMarkupPercent = 10m,
            ServiceMarkupsJson = """{"P": 25}""",
            ExcludedServiceTypesJson = """["T"]"""
        };

        var quote = await provider.GetRatesForAllServicesAsync(CreateValidRequest(currencyCode: "USD"), warehouseConfig);

        quote.ShouldNotBeNull();
        quote.Metadata.ShouldNotBeNull();
        quote.Errors.ShouldBeEmpty();
        quote.ServiceLevels.Count.ShouldBe(2);

        var levels = quote.ServiceLevels.ToList();
        // W = 45.00 * 1.10 = 49.50; P = 42.50 * 1.25 = 53.13 (sorted ascending by marked-up cost!)
        levels[0].ServiceCode.ShouldBe("W");
        levels[0].TotalCost.ShouldBe(49.50m);
        levels[1].ServiceCode.ShouldBe("P");
        levels[1].TotalCost.ShouldBe(53.13m);
    }

    [Fact]
    public async Task GetRatesForServicesAsync_FiltersServicesAndAppliesOptionMarkupAndCustomName()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SampleSuccessResponseJson, Encoding.UTF8, "application/json")
        }));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var optionId = Guid.NewGuid();
        var options = new List<ShippingOptionSnapshot>
        {
            new()
            {
                Id = optionId,
                Name = "Express International",
                ProviderKey = "dhl",
                ServiceType = "P",
                ProviderSettings = """{"markup":"15"}"""
            }
        };

        var quote = await provider.GetRatesForServicesAsync(CreateValidRequest(currencyCode: "USD"), ["P"], options);

        quote.ShouldNotBeNull();
        quote.ServiceLevels.Count.ShouldBe(1);
        var level = quote.ServiceLevels.Single();
        level.ServiceCode.ShouldBe("P");
        level.ServiceName.ShouldBe("Express International");
        level.TotalCost.ShouldBe(48.88m); // 42.50 * 1.15 = 48.875 -> 48.88
        level.ExtendedProperties!["ShippingOptionId"].ShouldBe(optionId.ToString());
        level.ExtendedProperties["trackingUrlTemplate"].ShouldContain("dhl.com");
    }

    #endregion

    #region Helpers

    private DhlShippingProvider CreateProvider(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler);
        return CreateProviderWithSharedClient(client);
    }

    private DhlShippingProvider CreateProviderWithSharedClient(HttpClient client)
    {
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("DHL")).Returns(client);

        return new DhlShippingProvider(
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            _exchangeRateCacheMock.Object,
            _currencyServiceMock.Object,
            factoryMock.Object);
    }

    private static Task ConfigureValidAsync(
        DhlShippingProvider provider,
        string environment = "sandbox",
        bool isCustomsDeclarable = false,
        string offsetDays = "1")
    {
        var settingsJson = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["apiKey"] = "dhl-api-key",
            ["apiSecret"] = "dhl-api-secret",
            ["accountNumber"] = "123456789",
            ["environment"] = environment,
            ["isCustomsDeclarable"] = isCustomsDeclarable ? "true" : "false",
            ["plannedShippingDaysOffset"] = offsetDays
        });

        return provider.ConfigureAsync(new ShippingProviderConfiguration
        {
            ProviderKey = "dhl",
            IsEnabled = true,
            SettingsJson = settingsJson
        }).AsTask();
    }

    private static ShippingQuoteRequest CreateValidRequest(string currencyCode = "USD") => new()
    {
        CountryCode = "US",
        PostalCode = "10001",
        City = "New York",
        CurrencyCode = currencyCode,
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
            PostalCode = "10001",
            CountryCode = "US"
        },
        Packages = [new ShipmentPackage(1.5m, 20m, 15m, 10m)]
    };

    private const string SampleSuccessResponseJson = """
        {
          "products": [
            {
              "productName": "EXPRESS 12:00",
              "productCode": "T",
              "totalPrice": [
                { "currencyType": "BILLC", "priceCurrency": "USD", "price": 68.00 }
              ],
              "deliveryCapabilities": {
                "totalTransitDays": 2,
                "estimatedDeliveryDateAndTime": "2026-12-09T12:00:00"
              }
            },
            {
              "productName": "EXPRESS WORLDWIDE",
              "productCode": "P",
              "totalPrice": [
                { "currencyType": "PULCL", "priceCurrency": "GBP", "price": 33.00 },
                { "currencyType": "BILLC", "priceCurrency": "USD", "price": 42.50 }
              ],
              "deliveryCapabilities": {
                "totalTransitDays": 3,
                "estimatedDeliveryDateAndTime": "2026-12-10T23:59:00"
              }
            }
          ]
        }
        """;

    private const string SampleThreeProductResponseJson = """
        {
          "products": [
            {
              "productName": "EXPRESS 12:00",
              "productCode": "T",
              "totalPrice": [{ "currencyType": "BILLC", "priceCurrency": "USD", "price": 68.00 }]
            },
            {
              "productName": "ECONOMY SELECT",
              "productCode": "W",
              "totalPrice": [{ "currencyType": "BILLC", "priceCurrency": "USD", "price": 45.00 }]
            },
            {
              "productName": "EXPRESS WORLDWIDE",
              "productCode": "P",
              "totalPrice": [{ "currencyType": "BILLC", "priceCurrency": "USD", "price": 42.50 }]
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
