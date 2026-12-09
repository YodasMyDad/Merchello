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
using Merchello.Core.Shipping.Providers.UPS;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shipping.Providers.UPS;

public class UpsShippingProviderTests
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

    public UpsShippingProviderTests()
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
        metadata.Key.ShouldBe("ups");
        metadata.Key.ShouldNotContain(":");
        metadata.DisplayName.ShouldBe("UPS");
        metadata.IconSvg.ShouldBe(ProviderBrandLogoCatalog.Ups);
        metadata.SupportsRealTimeRates.ShouldBeTrue();
        metadata.SupportsTracking.ShouldBeTrue();
        metadata.SupportsInternational.ShouldBeTrue();
        metadata.RequiresFullAddress.ShouldBeTrue();
        metadata.RatesIncludeTax.ShouldBeFalse();
        metadata.SetupInstructions.ShouldNotBeNullOrWhiteSpace();
        metadata.ConfigCapabilities.HasLocationBasedCosts.ShouldBeFalse();
        metadata.ConfigCapabilities.HasWeightTiers.ShouldBeFalse();
        metadata.ConfigCapabilities.UsesLiveRates.ShouldBeTrue();
        metadata.ConfigCapabilities.RequiresGlobalConfig.ShouldBeTrue();

        var serviceTypes = await provider.GetSupportedServiceTypesAsync();
        serviceTypes.Count.ShouldBeGreaterThanOrEqualTo(20);
        serviceTypes.Select(s => s.Code).ShouldContain("03");
        serviceTypes.Select(s => s.Code).ShouldContain("02");
        serviceTypes.Select(s => s.Code).ShouldContain("01");
        serviceTypes.Select(s => s.Code).ShouldContain("07");
        serviceTypes.Select(s => s.Code).ShouldContain("17");
        serviceTypes.Select(s => s.Code).ShouldContain("72");
        serviceTypes.All(s => s.ProviderKey == "ups").ShouldBeTrue();

        var available = await provider.GetAvailableServicesAsync("US", "30005", "US", "10001");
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
        fields.Single(f => f.Key == "useNegotiatedRates").FieldType.ShouldBe(ConfigurationFieldType.Checkbox);
        fields.Single(f => f.Key == "pickupType").FieldType.ShouldBe(ConfigurationFieldType.Select);
        fields.Single(f => f.Key == "customerClassification").FieldType.ShouldBe(ConfigurationFieldType.Select);
        fields.Single(f => f.Key == "residentialDelivery").FieldType.ShouldBe(ConfigurationFieldType.Checkbox);
    }

    #endregion

    #region ConfigureAsync & IsAvailableFor

    [Fact]
    public async Task ConfigureAsync_HandlesNullInvalidBoolValuesAndMissingCredentials_WithoutThrowing()
    {
        using var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var request = CreateUsDomesticRequest();

        provider.IsAvailableFor(request).ShouldBeFalse();

        await provider.ConfigureAsync(null);
        provider.IsAvailableFor(request).ShouldBeFalse();

        await Should.NotThrowAsync(async () =>
            await provider.ConfigureAsync(new ShippingProviderConfiguration
            {
                ProviderKey = "ups",
                SettingsJson = "{ broken-json"
            }));
        provider.IsAvailableFor(request).ShouldBeFalse();

        // JSON native booleans in SettingsJson must parse cleanly without throwing
        await provider.ConfigureAsync(new ShippingProviderConfiguration
        {
            ProviderKey = "ups",
            SettingsJson = """{"clientId":"cid","clientSecret":"sec","accountNumber":"123456","useNegotiatedRates":true,"residentialDelivery":true}"""
        });
        provider.IsAvailableFor(request).ShouldBeTrue();

        await provider.ConfigureAsync(null);
        provider.IsAvailableFor(request).ShouldBeFalse();
    }

    #endregion

    #region OAuth String expires_in, Shoptimeintransit v2409, Units, International, Transit Parsing

    [Fact]
    public async Task GetRatesAsync_UsOrigin_ParsesStringExpiresInCallsShoptimeintransitWithLbsInAndParsesTimeInTransit()
    {
        List<HttpRequestMessage> capturedRequests = [];
        string? capturedRateBody = null;

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedRequests.Add(req);
            if (req.RequestUri!.AbsolutePath.EndsWith("/security/v1/oauth/token", StringComparison.Ordinal))
            {
                // UPS OAuth returns expires_in as a JSON STRING per official OpenAPI spec!
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"ups-live-token","token_type":"Bearer","expires_in":"14400","status":"approved"}""");
            }

            capturedRateBody = await req.Content!.ReadAsStringAsync(ct);
            return JsonResponse(HttpStatusCode.OK, SampleUpsV2409ResponseJson);
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(
            provider,
            environment: "production",
            useNegotiatedRates: true,
            pickupType: "01",
            customerClassification: "00",
            residentialDelivery: true);

        var quote = await provider.GetRatesAsync(CreateUsDomesticRequest());

        // Verify OAuth call (Basic auth + x-merchant-id header) & Rating v2409 Shoptimeintransit URL
        capturedRequests.Count.ShouldBe(2);
        capturedRequests[0].RequestUri!.ToString().ShouldBe("https://onlinetools.ups.com/security/v1/oauth/token");
        capturedRequests[0].Headers.Authorization!.Scheme.ShouldBe("Basic");
        capturedRequests[0].Headers.GetValues("x-merchant-id").Single().ShouldBe("A1B2C3");

        capturedRequests[1].RequestUri!.ToString().ShouldBe("https://onlinetools.ups.com/api/rating/v2409/Shoptimeintransit");
        capturedRequests[1].Headers.Authorization!.Scheme.ShouldBe("Bearer");
        capturedRequests[1].Headers.Authorization!.Parameter.ShouldBe("ups-live-token");
        capturedRequests[1].Headers.Contains("transId").ShouldBeTrue();
        capturedRequests[1].Headers.GetValues("transactionSrc").Single().ShouldBe("Merchello");

        // Verify v2409 request payload
        using var doc = JsonDocument.Parse(capturedRateBody!);
        var rateRequest = doc.RootElement.GetProperty("RateRequest");
        rateRequest.GetProperty("Request").GetProperty("RequestOption").GetString().ShouldBe("Shoptimeintransit");
        rateRequest.GetProperty("Request").GetProperty("SubVersion").GetString().ShouldBe("2409");
        rateRequest.GetProperty("PickupType").GetProperty("Code").GetString().ShouldBe("01");
        rateRequest.GetProperty("CustomerClassification").GetProperty("Code").GetString().ShouldBe("00");

        var shipment = rateRequest.GetProperty("Shipment");
        shipment.GetProperty("Shipper").GetProperty("ShipperNumber").GetString().ShouldBe("A1B2C3");
        shipment.GetProperty("ShipFrom").GetProperty("Address").GetProperty("CountryCode").GetString().ShouldBe("US");
        shipment.GetProperty("ShipTo").GetProperty("Address").GetProperty("ResidentialAddressIndicator").GetString().ShouldBe("Y");
        shipment.GetProperty("ShipmentRatingOptions").GetProperty("NegotiatedRatesIndicator").GetString().ShouldBe("Y");
        shipment.GetProperty("ShipmentTotalWeight").GetProperty("UnitOfMeasurement").GetProperty("Code").GetString().ShouldBe("LBS");
        shipment.GetProperty("ShipmentTotalWeight").GetProperty("UnitOfMeasurement").GetProperty("Description").GetString().ShouldBe("Pounds");
        shipment.TryGetProperty("InvoiceLineTotal", out _).ShouldBeFalse(); // Domestic

        var pkg = shipment.GetProperty("Package")[0];
        pkg.GetProperty("PackagingType").GetProperty("Code").GetString().ShouldBe("02");
        pkg.GetProperty("PackagingType").GetProperty("Description").GetString().ShouldNotBeNullOrWhiteSpace();
        pkg.GetProperty("PackageWeight").GetProperty("UnitOfMeasurement").GetProperty("Code").GetString().ShouldBe("LBS");
        pkg.GetProperty("PackageWeight").GetProperty("UnitOfMeasurement").GetProperty("Description").GetString().ShouldBe("Pounds");
        pkg.GetProperty("Dimensions").GetProperty("UnitOfMeasurement").GetProperty("Code").GetString().ShouldBe("IN");
        pkg.GetProperty("Dimensions").GetProperty("UnitOfMeasurement").GetProperty("Description").GetString().ShouldBe("Inches");

        // Verify parsed rates: TimeInTransit.BusinessDaysInTransit for Ground (03), negotiated rate, zone
        quote.ShouldNotBeNull();
        quote.Metadata.ShouldNotBeNull();
        quote.Errors.ShouldBeEmpty();
        quote.ServiceLevels.Count.ShouldBe(2);

        var levels = quote.ServiceLevels.ToList();
        levels[0].ServiceCode.ShouldBe("03");
        levels[0].ServiceName.ShouldBe("UPS Ground");
        levels[0].TotalCost.ShouldBe(11.45m); // Negotiated rate preferred over TotalCharges (14.20)
        levels[0].TransitTime.ShouldBe(TimeSpan.FromDays(4)); // Parsed from TimeInTransit.ServiceSummary.EstimatedArrival
        levels[0].EstimatedDeliveryDate.ShouldBe(new DateTime(2026, 12, 15));
        levels[0].ExtendedProperties!["zone"].ShouldBe("004");
        levels[0].ExtendedProperties!["trackingUrlTemplate"].ShouldContain("ups.com");

        levels[1].ServiceCode.ShouldBe("01");
        levels[1].ServiceName.ShouldBe("UPS Next Day Air");
        levels[1].TotalCost.ShouldBe(44.90m);
        levels[1].TransitTime.ShouldBe(TimeSpan.FromDays(1));
        levels[1].EstimatedDeliveryDate.ShouldBe(new DateTime(2026, 12, 11));
    }

    [Fact]
    public async Task GetRatesAsync_GbDomesticAndInternational_UsesKgsCmFallbackDimsAndInvoiceLineTotal()
    {
        List<string> capturedBodies = [];
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/security/v1/oauth/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"ups-eu-tok","expires_in":"3600"}""");
            }

            capturedBodies.Add(await req.Content!.ReadAsStringAsync(ct));
            return JsonResponse(HttpStatusCode.OK, SampleUpsV2409ResponseJson);
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider, environment: "sandbox", customerClassification: "00");

        // 1. GB -> GB domestic without dimensions MUST include 10x10x10 CM fallback & omit US-only CustomerClassification
        var gbDomestic = new ShippingQuoteRequest
        {
            CountryCode = "GB",
            PostalCode = "EC1A 1BB",
            City = "London",
            CurrencyCode = "USD",
            OriginAddress = new Address { AddressOne = "1 High St", TownCity = "Manchester", PostalCode = "M1 1AE", CountryCode = "GB" },
            DestinationAddress = new Address { AddressOne = "2 Cheapside", TownCity = "London", PostalCode = "EC1A 1BB", CountryCode = "GB" },
            Packages = [new ShipmentPackage(2.0m)]
        };

        await provider.GetRatesAsync(gbDomestic);

        using var gbDoc = JsonDocument.Parse(capturedBodies[0]);
        var gbRateReq = gbDoc.RootElement.GetProperty("RateRequest");
        gbRateReq.TryGetProperty("CustomerClassification", out _).ShouldBeFalse(); // US origins only!
        var gbPkg = gbRateReq.GetProperty("Shipment").GetProperty("Package")[0];
        gbPkg.GetProperty("PackageWeight").GetProperty("UnitOfMeasurement").GetProperty("Code").GetString().ShouldBe("KGS");
        gbPkg.GetProperty("Dimensions").GetProperty("UnitOfMeasurement").GetProperty("Code").GetString().ShouldBe("CM");
        gbPkg.GetProperty("Dimensions").GetProperty("Length").GetString().ShouldBe("10");

        // 2. GB -> US international MUST include InvoiceLineTotal with ItemsSubtotal
        var intlRequest = new ShippingQuoteRequest
        {
            CountryCode = "US",
            RegionCode = "NY",
            PostalCode = "10001",
            City = "New York",
            CurrencyCode = "USD",
            ItemsSubtotal = 249.50m,
            OriginAddress = new Address { AddressOne = "1 High St", TownCity = "London", PostalCode = "SW1A 1AA", CountryCode = "GB" },
            DestinationAddress = new Address { AddressOne = "350 5th Ave", TownCity = "New York", CountyState = new CountyState { RegionCode = "NY" }, PostalCode = "10001", CountryCode = "US" },
            Packages = [new ShipmentPackage(1.5m, 20m, 15m, 10m)]
        };

        await provider.GetRatesAsync(intlRequest);

        using var intlDoc = JsonDocument.Parse(capturedBodies[1]);
        var invoiceTotal = intlDoc.RootElement.GetProperty("RateRequest").GetProperty("Shipment").GetProperty("InvoiceLineTotal");
        invoiceTotal.GetProperty("CurrencyCode").GetString().ShouldBe("USD");
        invoiceTotal.GetProperty("MonetaryValue").GetString().ShouldBe("249.50");
    }

    [Fact]
    public async Task GetRatesAsync_On401Unauthorized_EvictsTokenAndRetriesOnce()
    {
        var tokenCalls = 0;
        var rateCalls = 0;
        List<string?> tokensSeen = [];

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/security/v1/oauth/token", StringComparison.Ordinal))
            {
                tokenCalls++;
                var token = tokenCalls == 1 ? "expired-ups-tok" : "fresh-ups-tok";
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$$"""{"access_token":"{{{token}}}","expires_in":"3600"}"""));
            }

            rateCalls++;
            tokensSeen.Add(req.Headers.Authorization?.Parameter);
            if (rateCalls == 1)
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.Unauthorized, """{"response":{"errors":[{"code":"250002","message":"Invalid Authentication Information"}]}}"""));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.OK, SampleUpsV2409ResponseJson));
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var quote = await provider.GetRatesAsync(CreateUsDomesticRequest());

        tokenCalls.ShouldBe(2);
        rateCalls.ShouldBe(2);
        tokensSeen.ShouldBe(["expired-ups-tok", "fresh-ups-tok"]);
        quote.ShouldNotBeNull();
        quote.Errors.ShouldBeEmpty();
        quote.ServiceLevels.Count.ShouldBe(2);
    }

    [Fact]
    public async Task GetRatesAsync_ConvertsCurrencyFailsClosedAndAppliesWarehouseConfig()
    {
        _exchangeRateCacheMock
            .Setup(x => x.GetRateAsync("USD", "GBP", It.IsAny<CancellationToken>()))
            .ReturnsAsync(0.80m);

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/security/v1/oauth/token", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"access_token":"tok","expires_in":"3600"}"""));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.OK, SampleUpsV2409ResponseJson));
        });

        using var provider = CreateProvider(handler);
        await ConfigureValidAsync(provider);

        var warehouseConfig = new WarehouseProviderConfig
        {
            WarehouseId = Guid.NewGuid(),
            ProviderKey = "ups",
            IsEnabled = true,
            DefaultMarkupPercent = 10m,
            ExcludedServiceTypesJson = """["01"]"""
        };

        var quote = await provider.GetRatesForAllServicesAsync(CreateUsDomesticRequest(currencyCode: "GBP"), warehouseConfig);

        quote.ShouldNotBeNull();
        quote.Metadata.ShouldNotBeNull();
        quote.ServiceLevels.Count.ShouldBe(1);
        var ground = quote.ServiceLevels.Single();
        ground.ServiceCode.ShouldBe("03");
        ground.CurrencyCode.ShouldBe("GBP");
        ground.TotalCost.ShouldBe(10.08m); // 11.45 * 0.80 = 9.16; * 1.10 = 10.076 -> 10.08
    }

    #endregion

    #region Helpers

    private UpsShippingProvider CreateProvider(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("UPS")).Returns(client);

        return new UpsShippingProvider(
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            _exchangeRateCacheMock.Object,
            _currencyServiceMock.Object,
            factoryMock.Object);
    }

    private static Task ConfigureValidAsync(
        UpsShippingProvider provider,
        string environment = "sandbox",
        bool useNegotiatedRates = false,
        string? pickupType = null,
        string? customerClassification = null,
        bool residentialDelivery = false)
    {
        var uniqueId = Guid.NewGuid().ToString("N");
        var settings = new Dictionary<string, string>
        {
            ["clientId"] = $"ups-client-{uniqueId}",
            ["clientSecret"] = $"ups-secret-{uniqueId}",
            ["accountNumber"] = "A1B2C3",
            ["environment"] = environment,
            ["useNegotiatedRates"] = useNegotiatedRates ? "true" : "false",
            ["residentialDelivery"] = residentialDelivery ? "true" : "false"
        };

        if (pickupType != null) settings["pickupType"] = pickupType;
        if (customerClassification != null) settings["customerClassification"] = customerClassification;

        return provider.ConfigureAsync(new ShippingProviderConfiguration
        {
            ProviderKey = "ups",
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
        ItemsSubtotal = 85.00m,
        OriginAddress = new Address
        {
            Name = "Main Warehouse",
            AddressOne = "55 Glenlake Pkwy",
            TownCity = "Atlanta",
            CountyState = new CountyState { RegionCode = "GA" },
            PostalCode = "30328",
            CountryCode = "US"
        },
        DestinationAddress = new Address
        {
            Name = "Jane Customer",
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

    private const string SampleUpsV2409ResponseJson = """
        {
          "RateResponse": {
            "Response": {
              "ResponseStatus": { "Code": "1", "Description": "Success" }
            },
            "RatedShipment": [
              {
                "Service": { "Code": "01", "Description": "UPS Next Day Air" },
                "Zone": "104",
                "TotalCharges": { "CurrencyCode": "USD", "MonetaryValue": "44.90" },
                "GuaranteedDelivery": {
                  "BusinessDaysInTransit": "1",
                  "DeliveryByTime": "10:30 A.M.",
                  "ScheduledDeliveryDate": "20261211"
                }
              },
              {
                "Service": { "Code": "03", "Description": "UPS Ground" },
                "Zone": "004",
                "TotalCharges": { "CurrencyCode": "USD", "MonetaryValue": "14.20" },
                "NegotiatedRateCharges": {
                  "TotalCharge": { "CurrencyCode": "USD", "MonetaryValue": "11.45" }
                },
                "TimeInTransit": {
                  "ServiceSummary": {
                    "EstimatedArrival": {
                      "BusinessDaysInTransit": "4",
                      "Arrival": { "Date": "20261215", "Time": "230000" }
                    }
                  }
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
