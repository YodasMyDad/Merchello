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
using Merchello.Core.Shipping.Providers.Shipmondo;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shipping.Providers.Shipmondo;

public class ShipmondoShippingProviderTests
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

    public ShipmondoShippingProviderTests()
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
        metadata.Key.ShouldBe("shipmondo");
        metadata.Key.ShouldNotContain(":");
        metadata.DisplayName.ShouldBe("Shipmondo");
        metadata.IconSvg.ShouldBe(ProviderBrandLogoCatalog.Shipmondo);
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
        serviceTypes.All(s => s.ProviderKey == "shipmondo").ShouldBeTrue();

        var available = await provider.GetAvailableServicesAsync("DK", "5000", "DK", "2100");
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

        var apiUser = fields.Single(f => f.Key == "apiUser");
        apiUser.FieldType.ShouldBe(ConfigurationFieldType.Text);
        apiUser.IsRequired.ShouldBeTrue();

        var apiKey = fields.Single(f => f.Key == "apiKey");
        apiKey.FieldType.ShouldBe(ConfigurationFieldType.Password);
        apiKey.IsSensitive.ShouldBeTrue();
        apiKey.IsRequired.ShouldBeTrue();

        var environment = fields.Single(f => f.Key == "environment");
        environment.FieldType.ShouldBe(ConfigurationFieldType.Select);
        environment.DefaultValue.ShouldBe("sandbox");

        var carrierCodes = fields.Single(f => f.Key == "carrierCodes");
        carrierCodes.FieldType.ShouldBe(ConfigurationFieldType.Text);
        carrierCodes.IsRequired.ShouldBeFalse();

        var includeVat = fields.Single(f => f.Key == "includeVat");
        includeVat.FieldType.ShouldBe(ConfigurationFieldType.Checkbox);
        includeVat.DefaultValue.ShouldBe("false");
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
                ProviderKey = "shipmondo",
                SettingsJson = "{ invalid json"
            }));
        provider.IsAvailableFor(request).ShouldBeFalse();

        await provider.ConfigureAsync(new ShippingProviderConfiguration
        {
            ProviderKey = "shipmondo",
            SettingsJson = """{"apiUser":"user-only"}"""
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
            CountryCode = "DK",
            IsEstimateMode = true,
            Packages = [new ShipmentPackage(1.5m)]
        }).ShouldBeFalse();

        provider.IsAvailableFor(new ShippingQuoteRequest
        {
            CountryCode = "DK",
            IsEstimateMode = false,
            Items = [],
            Packages = [new ShipmentPackage(1.5m)]
        }).ShouldBeTrue();

        provider.IsAvailableFor(new ShippingQuoteRequest
        {
            CountryCode = "DK",
            IsEstimateMode = false,
            Items = [new ShippingQuoteItem { IsShippable = true, Quantity = 1, TotalWeightKg = 0m }],
            Packages = []
        }).ShouldBeFalse();
    }

    #endregion

    #region Request Payload, Units, Auth, Carrier Filter, VAT Mode

    [Fact]
    public async Task GetRatesAsync_SendsBasicAuthGramsPayloadAndUsesPriceBeforeVatByDefault()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedRequest = req;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleQuotesResponseJson, Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(handler);
        using var provider = CreateProviderWithSharedClient(httpClient);
        await ConfigureValidAsync(provider, environment: "production", includeVat: false);

        var request = new ShippingQuoteRequest
        {
            CountryCode = "DK",
            PostalCode = "2100",
            City = "Copenhagen",
            CurrencyCode = "DKK",
            OriginAddress = new Address
            {
                AddressOne = "Hvilehøjvej 25",
                TownCity = "Odense SØ",
                PostalCode = "5220",
                CountryCode = "DK"
            },
            DestinationAddress = new Address
            {
                AddressOne = "Østerbrogade 10",
                TownCity = "Copenhagen",
                PostalCode = "2100",
                CountryCode = "DK"
            },
            Packages =
            [
                new ShipmentPackage(1.234m, 30.2m, 20.1m, 10.0m),
                new ShipmentPackage(0.0004m) // Rounds up to minimum 1 gram, no dimensions
            ]
        };

        var quote = await provider.GetRatesAsync(request);

        // Verify endpoint & per-request Basic Auth
        capturedRequest.ShouldNotBeNull();
        capturedRequest.Method.ShouldBe(HttpMethod.Post);
        capturedRequest.RequestUri!.ToString().ShouldBe("https://app.shipmondo.com/api/public/v3/quotes/list");
        capturedRequest.Headers.Authorization.ShouldNotBeNull();
        capturedRequest.Headers.Authorization.Scheme.ShouldBe("Basic");
        capturedRequest.Headers.Authorization.Parameter
            .ShouldBe(Convert.ToBase64String(Encoding.UTF8.GetBytes("shipmondo-user:shipmondo-secret")));
        httpClient.DefaultRequestHeaders.Authorization.ShouldBeNull();

        // Verify JSON payload: sender/receiver address1 + address2 + zipcode (OpenAPI v3) + parcels in grams & ceiling cm
        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;

        var sender = root.GetProperty("sender");
        sender.GetProperty("address1").GetString().ShouldBe("Hvilehøjvej 25");
        sender.GetProperty("zipcode").GetString().ShouldBe("5220");
        sender.GetProperty("city").GetString().ShouldBe("Odense SØ");
        sender.GetProperty("country_code").GetString().ShouldBe("DK");
        sender.TryGetProperty("address_1", out _).ShouldBeFalse();
        sender.TryGetProperty("zip_code", out _).ShouldBeFalse();

        var receiver = root.GetProperty("receiver");
        receiver.GetProperty("address1").GetString().ShouldBe("Østerbrogade 10");
        receiver.GetProperty("zipcode").GetString().ShouldBe("2100");
        receiver.GetProperty("city").GetString().ShouldBe("Copenhagen");
        receiver.GetProperty("country_code").GetString().ShouldBe("DK");

        var parcels = root.GetProperty("parcels");
        parcels.GetArrayLength().ShouldBe(2);
        parcels[0].GetProperty("quantity").GetInt32().ShouldBe(1);
        parcels[0].GetProperty("weight").GetInt32().ShouldBe(1234);
        parcels[0].GetProperty("length").GetInt32().ShouldBe(31);
        parcels[0].GetProperty("width").GetInt32().ShouldBe(21);
        parcels[0].GetProperty("height").GetInt32().ShouldBe(10);

        parcels[1].GetProperty("quantity").GetInt32().ShouldBe(1);
        parcels[1].GetProperty("weight").GetInt32().ShouldBe(1);
        parcels[1].TryGetProperty("length", out _).ShouldBeFalse();

        // Verify parsed quotes sorted ascending using price_before_vat
        quote.ShouldNotBeNull();
        quote.ProviderKey.ShouldBe("shipmondo");
        quote.ProviderName.ShouldBe("Shipmondo");
        quote.Metadata.ShouldNotBeNull();
        quote.Metadata!.RatesIncludeTax.ShouldBeFalse();
        provider.Metadata.RatesIncludeTax.ShouldBeFalse();
        quote.Errors.ShouldBeEmpty();
        quote.ServiceLevels.Count.ShouldBe(3);

        var levels = quote.ServiceLevels.ToList();
        levels[0].ServiceCode.ShouldBe("dao:DAO_DIRECT");
        levels[0].ServiceName.ShouldBe("DAO DAO_DIRECT"); // Fallback when description and product_name absent
        levels[0].TotalCost.ShouldBe(32.00m);
        levels[0].ExtendedProperties!["trackingUrlTemplate"].ShouldContain("dao.as");

        levels[1].ServiceCode.ShouldBe("gls:GLSDK_HD");
        levels[1].ServiceName.ShouldBe("GLS HomeDelivery");
        levels[1].TotalCost.ShouldBe(48.00m); // price_before_vat, NOT 60.00
        levels[1].ExtendedProperties.ShouldNotBeNull();
        levels[1].ExtendedProperties!["carrierCode"].ShouldBe("gls");
        levels[1].ExtendedProperties!["productCode"].ShouldBe("GLSDK_HD");
        levels[1].ExtendedProperties!["serviceCodes"].ShouldBe("EMAIL_NT,SMS_NT");
        levels[1].ExtendedProperties!["trackingUrlTemplate"].ShouldContain("gls-group.com");

        levels[2].ServiceCode.ShouldBe("pdk:PDK_MH");
        levels[2].ServiceName.ShouldBe("PostNord MyPack Home");
        levels[2].TotalCost.ShouldBe(55.00m);
        levels[2].ExtendedProperties!["trackingUrlTemplate"].ShouldContain("postnord.com");

        // Verify SelectionKey round-trip with colon inside ServiceCode
        var selectionKey = SelectionKeyExtensions.ForDynamicProvider(quote.ProviderKey, levels[1].ServiceCode);
        selectionKey.ShouldBe("dyn:shipmondo:gls:GLSDK_HD");
        SelectionKeyExtensions.TryParse(selectionKey, out var optionId, out var providerKey, out var serviceCode).ShouldBeTrue();
        optionId.ShouldBeNull();
        providerKey.ShouldBe("shipmondo");
        serviceCode.ShouldBe("gls:GLSDK_HD");
    }

    [Fact]
    public async Task GetRatesAsync_IncludeVatTrue_UsesGrossPriceAndFiltersByCarrierCodes()
    {
        Uri? capturedUri = null;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedUri = req.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleQuotesResponseJson, Encoding.UTF8, "application/json")
            });
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(
            provider,
            environment: "sandbox",
            carrierCodes: "GLS, pdk",
            includeVat: true);

        var quote = await provider.GetRatesAsync(CreateValidRequest(currencyCode: "DKK"));

        capturedUri!.ToString().ShouldBe("https://sandbox.shipmondo.com/api/public/v3/quotes/list");
        provider.Metadata.RatesIncludeTax.ShouldBeTrue();
        quote.ShouldNotBeNull();
        quote.Metadata.ShouldNotBeNull();
        quote.Metadata!.RatesIncludeTax.ShouldBeTrue();
        quote.ServiceLevels.Count.ShouldBe(2);

        var levels = quote.ServiceLevels.ToList();
        levels[0].ServiceCode.ShouldBe("gls:GLSDK_HD");
        levels[0].TotalCost.ShouldBe(60.00m); // Gross price with VAT
        levels[1].ServiceCode.ShouldBe("pdk:PDK_MH");
        levels[1].TotalCost.ShouldBe(68.75m); // Gross price with VAT
    }

    [Fact]
    public async Task Metadata_RatesIncludeTax_ReflectsIncludeVatSetting()
    {
        using var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));

        // Default before configuration is false
        provider.Metadata.RatesIncludeTax.ShouldBeFalse();

        // Configured with default includeVat = false
        await ConfigureValidAsync(provider, includeVat: false);
        provider.Metadata.RatesIncludeTax.ShouldBeFalse();

        // Configured with includeVat = "true" -> RatesIncludeTax becomes true
        await ConfigureValidAsync(provider, includeVat: true);
        provider.Metadata.RatesIncludeTax.ShouldBeTrue();

        // Reconfigured back to includeVat = "false" -> RatesIncludeTax becomes false
        await ConfigureValidAsync(provider, includeVat: false);
        provider.Metadata.RatesIncludeTax.ShouldBeFalse();

        // Configured with includeVat = "true" then cleared with null -> false
        await ConfigureValidAsync(provider, includeVat: true);
        provider.Metadata.RatesIncludeTax.ShouldBeTrue();
        await provider.ConfigureAsync(null);
        provider.Metadata.RatesIncludeTax.ShouldBeFalse();
    }

    [Fact]
    public async Task GetRatesAsync_WhenReconfiguredConcurrently_UsesSnapshottedClientAndIncludeVat()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new StubHttpMessageHandler(async (_, _) =>
        {
            requestStarted.TrySetResult();
            await releaseResponse.Task;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleQuotesResponseJson, Encoding.UTF8, "application/json")
            };
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider, includeVat: true);

        var inFlightQuoteTask = provider.GetRatesAsync(CreateValidRequest(currencyCode: "DKK"));
        await requestStarted.Task;

        // Reconfigure to null while the quote call is in flight
        await provider.ConfigureAsync(null);
        provider.Metadata.RatesIncludeTax.ShouldBeFalse();

        releaseResponse.SetResult();

        var quote = await inFlightQuoteTask;
        quote.ShouldNotBeNull();
        quote.Errors.ShouldBeEmpty();
        quote.Metadata.ShouldNotBeNull();
        quote.Metadata!.RatesIncludeTax.ShouldBeTrue();
        quote.ServiceLevels.Single(s => s.ServiceCode == "gls:GLSDK_HD").TotalCost.ShouldBe(60.00m);
    }

    [Fact]
    public async Task GetRatesAsync_UsesFallbackWeightAndNullDestinationAddressGracefully()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleQuotesResponseJson, Encoding.UTF8, "application/json")
            };
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var request = new ShippingQuoteRequest
        {
            CountryCode = "SE",
            PostalCode = "11122",
            City = "Stockholm",
            DestinationAddress = null,
            CurrencyCode = "DKK",
            Packages = [],
            Items = [new ShippingQuoteItem { IsShippable = true, Quantity = 1, TotalWeightKg = 0.25m }]
        };

        var quote = await provider.GetRatesAsync(request);

        quote.ShouldNotBeNull();
        quote.Errors.ShouldBeEmpty();

        using var doc = JsonDocument.Parse(capturedBody!);
        var receiver = doc.RootElement.GetProperty("receiver");
        receiver.GetProperty("country_code").GetString().ShouldBe("SE");
        receiver.GetProperty("zipcode").GetString().ShouldBe("11122");
        receiver.GetProperty("city").GetString().ShouldBe("Stockholm");
        receiver.GetProperty("address1").GetString().ShouldBe(string.Empty);

        var parcel = doc.RootElement.GetProperty("parcels")[0];
        parcel.GetProperty("weight").GetInt32().ShouldBe(500); // Fallback 0.5kg = 500g
    }

    [Fact]
    public async Task GetAvailableServicesAsync_WhenConfigured_QueriesProductsEndpointAndRespectsCarrierFilter()
    {
        Uri? capturedUri = null;
        const string productsJson = """
            [
              {
                "code": "GLSDK_SD",
                "name": "Shop Delivery",
                "available": true,
                "carrier": { "code": "gls", "name": "GLS Denmark" }
              },
              {
                "code": "PDK_MH",
                "name": "MyPack Home",
                "available": true,
                "carrier": { "code": "pdk", "name": "PostNord Denmark" }
              },
              {
                "code": "DAO_SHOP",
                "name": "Pakkeshop",
                "available": false,
                "carrier": { "code": "dao", "name": "DAO" }
              }
            ]
            """;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedUri = req.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(productsJson, Encoding.UTF8, "application/json")
            });
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider, environment: "production", carrierCodes: "gls");

        var services = await provider.GetAvailableServicesAsync("DK", "5220", "DK", "2100");

        capturedUri!.ToString().ShouldBe("https://app.shipmondo.com/api/public/v3/products?sender_country_code=DK&receiver_country_code=DK&per_page=50");
        services.ShouldNotBeNull();
        services.Count.ShouldBe(1);
        services.Single().Code.ShouldBe("gls:GLSDK_SD");
    }

    #endregion

    #region Currency Conversion & Fail-Closed Behavior

    [Fact]
    public async Task GetRatesAsync_ConvertsCurrencyAndFailsClosedWhenMissing()
    {
        const string mixedCurrencyQuotes = """
            [
              {
                "carrier_code": "gls",
                "product_code": "GLSDK_HD",
                "description": "GLS HomeDelivery",
                "price_before_vat": 100.00,
                "price": 125.00,
                "currency_code": "DKK"
              },
              {
                "carrier_code": "bring",
                "product_code": "BRING_HD",
                "description": "Bring Home Delivery",
                "price_before_vat": 150.00,
                "price": 187.50,
                "currency": "NOK"
              },
              {
                "carrier_code": "bring",
                "product_code": "BRING_PP",
                "description": "Bring PickUp Parcel",
                "price_before_vat": 90.00,
                "price": 112.50,
                "currency": "NOK"
              }
            ]
            """;

        _exchangeRateCacheMock
            .Setup(x => x.GetRateAsync("DKK", "EUR", It.IsAny<CancellationToken>()))
            .ReturnsAsync(0.134m);
        _exchangeRateCacheMock
            .Setup(x => x.GetRateAsync("NOK", "EUR", It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(mixedCurrencyQuotes, Encoding.UTF8, "application/json")
        }));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var quote = await provider.GetRatesAsync(CreateValidRequest(currencyCode: "EUR"));

        quote.ShouldNotBeNull();
        quote.ServiceLevels.Count.ShouldBe(1);
        quote.ServiceLevels.Single().ServiceCode.ShouldBe("gls:GLSDK_HD");
        quote.ServiceLevels.Single().TotalCost.ShouldBe(13.40m); // 100.00 * 0.134
        quote.ServiceLevels.Single().CurrencyCode.ShouldBe("EUR");

        // Fail-closed: both NOK quotes omitted, only 1 error recorded
        quote.Errors.Count.ShouldBe(1);
        quote.Errors.Single().ShouldContain("NOK");
        quote.Errors.Single().ShouldContain("EUR");

        _exchangeRateCacheMock.Verify(
            x => x.GetRateAsync("NOK", "EUR", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    #endregion

    #region Error Handling & Warehouse Config

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"Invalid receiver zip_code"}""")]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":"Unauthorized"}""")]
    [InlineData(HttpStatusCode.InternalServerError, "<html>500 Error</html>")]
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
        var handler = new StubHttpMessageHandler((_, _) => throw new HttpRequestException("Timeout contacting Shipmondo"));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var quote = await provider.GetRatesAsync(CreateValidRequest());

        quote.ShouldNotBeNull();
        quote.ServiceLevels.ShouldBeEmpty();
        quote.Errors.ShouldContain(e => e.Contains("Timeout contacting Shipmondo"));
    }

    [Fact]
    public async Task Dispose_DoesNotDisposeFactoryProvidedHttpClient()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SampleQuotesResponseJson, Encoding.UTF8, "application/json")
        }));

        using var sharedClient = new HttpClient(handler);
        var provider = CreateProviderWithSharedClient(sharedClient);
        await ConfigureValidAsync(provider);
        provider.Dispose();

        using var checkResponse = await sharedClient.GetAsync("https://example.com");
        checkResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetRatesForAllServicesAsync_AppliesWarehouseMarkupExclusionsAndSorting()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SampleQuotesResponseJson, Encoding.UTF8, "application/json")
        }));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var warehouseConfig = new WarehouseProviderConfig
        {
            WarehouseId = Guid.NewGuid(),
            ProviderKey = "shipmondo",
            IsEnabled = true,
            DefaultMarkupPercent = 10m,
            ServiceMarkupsJson = """{"gls:GLSDK_HD": 50}""",
            ExcludedServiceTypesJson = """["dao:DAO_DIRECT"]"""
        };

        var quote = await provider.GetRatesForAllServicesAsync(CreateValidRequest(currencyCode: "DKK"), warehouseConfig);

        quote.ShouldNotBeNull();
        quote.Metadata.ShouldNotBeNull();
        quote.ServiceLevels.Count.ShouldBe(2);

        var levels = quote.ServiceLevels.ToList();
        // pdk = 55 * 1.10 = 60.50; gls = 48 * 1.50 = 72.00 (sorted ascending after markup!)
        levels[0].ServiceCode.ShouldBe("pdk:PDK_MH");
        levels[0].TotalCost.ShouldBe(60.50m);
        levels[1].ServiceCode.ShouldBe("gls:GLSDK_HD");
        levels[1].TotalCost.ShouldBe(72.00m);
    }

    [Fact]
    public async Task GetRatesForServicesAsync_FiltersAndAppliesOptionSettings()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SampleQuotesResponseJson, Encoding.UTF8, "application/json")
        }));

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var optionId = Guid.NewGuid();
        var options = new List<ShippingOptionSnapshot>
        {
            new()
            {
                Id = optionId,
                Name = "GLS Home",
                ProviderKey = "shipmondo",
                ServiceType = "gls:GLSDK_HD",
                ProviderSettings = """{"markup":"25"}"""
            }
        };

        var quote = await provider.GetRatesForServicesAsync(CreateValidRequest(currencyCode: "DKK"), ["gls:GLSDK_HD"], options);

        quote.ShouldNotBeNull();
        quote.ServiceLevels.Count.ShouldBe(1);
        var level = quote.ServiceLevels.Single();
        level.ServiceCode.ShouldBe("gls:GLSDK_HD");
        level.ServiceName.ShouldBe("GLS Home");
        level.TotalCost.ShouldBe(60.00m); // 48.00 * 1.25
        level.ExtendedProperties!["ShippingOptionId"].ShouldBe(optionId.ToString());
        level.ExtendedProperties["carrierCode"].ShouldBe("gls");
    }

    #endregion

    #region Helpers

    private ShipmondoShippingProvider CreateProvider(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler);
        return CreateProviderWithSharedClient(client);
    }

    private ShipmondoShippingProvider CreateProviderWithSharedClient(HttpClient client)
    {
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("Shipmondo")).Returns(client);

        return new ShipmondoShippingProvider(
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "DKK" }),
            _exchangeRateCacheMock.Object,
            _currencyServiceMock.Object,
            factoryMock.Object);
    }

    private static Task ConfigureValidAsync(
        ShipmondoShippingProvider provider,
        string environment = "sandbox",
        string? carrierCodes = null,
        bool includeVat = false)
    {
        var settings = new Dictionary<string, string>
        {
            ["apiUser"] = "shipmondo-user",
            ["apiKey"] = "shipmondo-secret",
            ["environment"] = environment,
            ["includeVat"] = includeVat ? "true" : "false"
        };

        if (carrierCodes != null)
        {
            settings["carrierCodes"] = carrierCodes;
        }

        return provider.ConfigureAsync(new ShippingProviderConfiguration
        {
            ProviderKey = "shipmondo",
            IsEnabled = true,
            SettingsJson = JsonSerializer.Serialize(settings)
        }).AsTask();
    }

    private static ShippingQuoteRequest CreateValidRequest(string currencyCode = "DKK") => new()
    {
        CountryCode = "DK",
        PostalCode = "2100",
        City = "Copenhagen",
        CurrencyCode = currencyCode,
        OriginAddress = new Address
        {
            AddressOne = "Hvilehøjvej 25",
            TownCity = "Odense SØ",
            PostalCode = "5220",
            CountryCode = "DK"
        },
        DestinationAddress = new Address
        {
            AddressOne = "Østerbrogade 10",
            TownCity = "Copenhagen",
            PostalCode = "2100",
            CountryCode = "DK"
        },
        Packages = [new ShipmentPackage(1.5m, 30m, 20m, 10m)]
    };

    private const string SampleQuotesResponseJson = """
        [
          {
            "carrier_code": "pdk",
            "product_code": "PDK_MH",
            "product_name": "PostNord MyPack Home",
            "price_before_vat": 55.00,
            "price": 68.75,
            "currency_code": "DKK"
          },
          {
            "carrier_code": "gls",
            "product_code": "GLSDK_HD",
            "description": "GLS HomeDelivery",
            "service_codes": "EMAIL_NT,SMS_NT",
            "price_before_vat": 48.00,
            "price": 60.00,
            "currency_code": "DKK"
          },
          {
            "carrier_code": "dao",
            "product_code": "DAO_DIRECT",
            "price_before_vat": 32.00,
            "price": 40.00,
            "currency_code": "DKK"
          }
        ]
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
