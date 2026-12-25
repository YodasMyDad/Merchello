using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.BuiltIn;
using Merchello.Core.Tax.Providers.Models;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Tax.Providers;

public class TaxJarTaxProviderTests
{
    private static readonly AddressFactory AddressFactory = new();

    private static readonly HashSet<ConfigurationFieldType> ModalSupportedFieldTypes =
    [
        ConfigurationFieldType.Text,
        ConfigurationFieldType.Password,
        ConfigurationFieldType.Url,
        ConfigurationFieldType.Textarea,
        ConfigurationFieldType.Checkbox,
        ConfigurationFieldType.Select,
        ConfigurationFieldType.TaxGroupMapping
    ];

    private static ICurrencyService CreateCurrencyService()
        => new CurrencyService(Options.Create(new MerchelloSettings
        {
            StoreCurrencyCode = "USD",
            DefaultRounding = MidpointRounding.AwayFromZero
        }));

    private static ProviderHarness CreateHarness(
        Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>>? responder = null,
        IExchangeRateCache? exchangeRateCache = null)
    {
        var handler = new StubHttpMessageHandler(responder);
        var httpClient = new HttpClient(handler);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("TaxJar")).Returns(httpClient);

        var provider = new TaxJarTaxProvider(
            CreateCurrencyService(),
            factoryMock.Object,
            logger: null,
            storeSettingsService: null,
            exchangeRateCache: exchangeRateCache);
        return new ProviderHarness(provider, handler, httpClient);
    }

    private static TaxProviderConfiguration CreateValidConfig(
        string apiToken = "tj_sandbox_token_123",
        string environment = "sandbox",
        string fromCountry = "US",
        Dictionary<string, string>? overrides = null)
    {
        var values = new Dictionary<string, string>
        {
            ["apiToken"] = apiToken,
            ["environment"] = environment,
            ["fromCountry"] = fromCountry,
            ["fromState"] = "CA",
            ["fromZip"] = "94111",
            ["fromCity"] = "San Francisco",
            ["fromStreet"] = "600 Montgomery St"
        };

        if (overrides != null)
        {
            foreach (var kvp in overrides)
            {
                values[kvp.Key] = kvp.Value;
            }
        }

        return new TaxProviderConfiguration(values);
    }

    private static Address CreateAddress(
        string? countryCode = "US",
        string? regionCode = "CA",
        string? postalCode = "90001",
        string? city = "Los Angeles",
        string? line1 = "123 Main Street")
    {
        var address = AddressFactory.CreateFromFormData(
            firstName: "Test",
            lastName: "Customer",
            address1: line1 ?? string.Empty,
            address2: null,
            city: city ?? string.Empty,
            postalCode: postalCode ?? string.Empty,
            countryCode: countryCode ?? string.Empty,
            regionCode: regionCode,
            phone: null,
            email: "test@example.com");

        address.CountryCode = countryCode;
        address.CountyState.RegionCode = regionCode;
        return address;
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json)
        => new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    #region Metadata & Configuration Fields

    [Fact]
    public void Metadata_HasExpectedValues()
    {
        using var provider = new TaxJarTaxProvider(CreateCurrencyService());

        provider.Metadata.Alias.ShouldBe("taxjar");
        provider.Metadata.DisplayName.ShouldBe("TaxJar");
        provider.Metadata.Icon.ShouldBe("icon-cloud");
        provider.Metadata.IconSvg.ShouldBe(ProviderBrandLogoCatalog.TaxJar);
        provider.Metadata.SupportsRealTimeCalculation.ShouldBeTrue();
        provider.Metadata.RequiresApiCredentials.ShouldBeTrue();
        provider.Metadata.Description.ShouldNotBeNullOrWhiteSpace();
        provider.Metadata.SetupInstructions.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task GetConfigurationFieldsAsync_ReturnsExpectedModalSupportedFields()
    {
        using var provider = new TaxJarTaxProvider(CreateCurrencyService());

        var fields = (await provider.GetConfigurationFieldsAsync()).ToList();

        fields.Count.ShouldBe(11);
        fields.ShouldAllBe(f => ModalSupportedFieldTypes.Contains(f.FieldType));

        var apiToken = fields.Single(f => f.Key == "apiToken");
        apiToken.FieldType.ShouldBe(ConfigurationFieldType.Password);
        apiToken.IsSensitive.ShouldBeTrue();
        apiToken.IsRequired.ShouldBeTrue();

        var environment = fields.Single(f => f.Key == "environment");
        environment.FieldType.ShouldBe(ConfigurationFieldType.Select);
        environment.IsRequired.ShouldBeTrue();
        environment.DefaultValue.ShouldBe("sandbox");
        environment.Options.ShouldNotBeNull();
        var envValues = environment.Options!.Select(o => o.Value).ToList();
        envValues.ShouldContain("sandbox");
        envValues.ShouldContain("production");

        var fromCountry = fields.Single(f => f.Key == "fromCountry");
        fromCountry.FieldType.ShouldBe(ConfigurationFieldType.Text);
        fromCountry.IsRequired.ShouldBeTrue();
        fromCountry.DefaultValue.ShouldBe("US");
        fromCountry.Placeholder.ShouldBe("US");

        fields.Single(f => f.Key == "fromState").FieldType.ShouldBe(ConfigurationFieldType.Text);
        fields.Single(f => f.Key == "fromZip").FieldType.ShouldBe(ConfigurationFieldType.Text);
        fields.Single(f => f.Key == "fromCity").FieldType.ShouldBe(ConfigurationFieldType.Text);
        fields.Single(f => f.Key == "fromStreet").FieldType.ShouldBe(ConfigurationFieldType.Text);

        var mappings = fields.Single(f => f.Key == "taxGroupMappings");
        mappings.FieldType.ShouldBe(ConfigurationFieldType.TaxGroupMapping);
        mappings.IsRequired.ShouldBeFalse();
        mappings.Placeholder.ShouldBe("20010");

        var defaultTaxCode = fields.Single(f => f.Key == "defaultTaxCode");
        defaultTaxCode.FieldType.ShouldBe(ConfigurationFieldType.Text);
        defaultTaxCode.IsRequired.ShouldBeFalse();

        var recordTransactions = fields.Single(f => f.Key == "recordTransactions");
        recordTransactions.FieldType.ShouldBe(ConfigurationFieldType.Checkbox);
        recordTransactions.IsRequired.ShouldBeFalse();
        recordTransactions.DefaultValue.ShouldBe("false");

        var enableLogging = fields.Single(f => f.Key == "enableLogging");
        enableLogging.FieldType.ShouldBe(ConfigurationFieldType.Checkbox);
        enableLogging.IsRequired.ShouldBeFalse();
        enableLogging.DefaultValue.ShouldBe("false");
    }

    [Fact]
    public async Task ConfigureAsync_WithInvalidFromCountryCode_RecordsValidationError()
    {
        using var harness = CreateHarness();

        await harness.Provider.ConfigureAsync(new TaxProviderConfiguration(new Dictionary<string, string>
        {
            ["apiToken"] = "tj_token_123",
            ["fromCountry"] = "USA"
        }));

        var validation = await harness.Provider.ValidateConfigurationAsync();
        validation.IsValid.ShouldBeFalse();
        validation.ErrorMessage.ShouldNotBeNull();
        validation.ErrorMessage.ShouldContain("two-letter");
    }

    #endregion

    #region ConfigureAsync & ValidateConfigurationAsync

    [Fact]
    public async Task ConfigureAsync_WithNullConfiguration_DoesNotThrowAndClearsConfiguration()
    {
        using var harness = CreateHarness();

        await harness.Provider.ConfigureAsync(CreateValidConfig());
        await harness.Provider.ConfigureAsync(null);

        var validation = await harness.Provider.ValidateConfigurationAsync();
        validation.IsValid.ShouldBeFalse();
        validation.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task ConfigureAsync_WithMissingApiToken_DoesNotThrowAndRecordsError()
    {
        using var harness = CreateHarness();

        await harness.Provider.ConfigureAsync(new TaxProviderConfiguration(new Dictionary<string, string>
        {
            ["apiToken"] = " ",
            ["fromCountry"] = "US"
        }));

        var validation = await harness.Provider.ValidateConfigurationAsync();
        validation.IsValid.ShouldBeFalse();
        validation.ErrorMessage.ShouldNotBeNull();
        validation.ErrorMessage.ShouldContain("API token");
    }

    [Fact]
    public async Task ConfigureAsync_WithMissingFromCountry_DoesNotThrowAndRecordsError()
    {
        using var harness = CreateHarness();

        await harness.Provider.ConfigureAsync(new TaxProviderConfiguration(new Dictionary<string, string>
        {
            ["apiToken"] = "tj_token_123",
            ["fromCountry"] = ""
        }));

        var validation = await harness.Provider.ValidateConfigurationAsync();
        validation.IsValid.ShouldBeFalse();
        validation.ErrorMessage.ShouldNotBeNull();
        validation.ErrorMessage.ShouldContain("fromCountry");
    }

    [Fact]
    public async Task ValidateConfigurationAsync_WhenNotConfigured_ReturnsInvalidWithoutHttpCall()
    {
        using var harness = CreateHarness();

        var result = await harness.Provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
        harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ValidateConfigurationAsync_SandboxValid_CallsSandboxCategoriesWithRequiredHeaders()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/nexus/regions", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """
                    {
                      "regions": [
                        { "country_code": "US", "region_code": "CA" },
                        { "country_code": "US", "region_code": "NY" }
                      ]
                    }
                    """));
            }

            return Task.FromResult(JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "categories": [
                    { "name": "Clothing", "product_tax_code": "20010", "description": "Apparel" },
                    { "name": "Digital Goods", "product_tax_code": "31000", "description": "Digital downloads" }
                  ]
                }
                """));
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig(apiToken: "tj_sbx_999", environment: "sandbox", fromCountry: "us"));

        var result = await harness.Provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeTrue();
        result.Details.ShouldNotBeNull();
        result.Details!["Environment"].ShouldBe("Sandbox");
        result.Details["CategoryCount"].ShouldBe("2");
        result.Details["OriginCountry"].ShouldBe("US");
        result.Details["NexusRegionCount"].ShouldBe("2");
        result.Details["NexusRegions"].ShouldBe("US-CA, US-NY");

        harness.Handler.Requests.Count.ShouldBe(2);
        var captured = harness.Handler.Requests[0];
        captured.Method.ShouldBe(HttpMethod.Get);
        captured.Uri.ToString().ShouldBe("https://api.sandbox.taxjar.com/v2/categories");
        captured.AuthorizationHeader.ShouldBe("Bearer tj_sbx_999");
        captured.ApiVersionHeader.ShouldBe("2022-01-24");
        captured.AcceptHeader.ShouldContain("application/json");
        harness.Handler.Requests[1].Uri.ToString().ShouldBe("https://api.sandbox.taxjar.com/v2/nexus/regions");

        // Shared HttpClient default headers must never be mutated.
        harness.HttpClient.DefaultRequestHeaders.Authorization.ShouldBeNull();
        harness.HttpClient.DefaultRequestHeaders.Contains("x-api-version").ShouldBeFalse();
    }

    [Fact]
    public async Task ValidateConfigurationAsync_ProductionValid_CallsProductionEndpoint()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/nexus/regions", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{ "regions": [] }"""));
            }

            return Task.FromResult(JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "categories": [
                    { "name": "Clothing", "product_tax_code": "20010", "description": "Apparel" }
                  ]
                }
                """));
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig(apiToken: "tj_live_999", environment: "production", fromCountry: "US"));

        var result = await harness.Provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeTrue();
        result.Details.ShouldNotBeNull();
        result.Details!["Environment"].ShouldBe("Production");
        result.Details["CategoryCount"].ShouldBe("1");
        result.Details["NexusRegionCount"].ShouldBe("0");
        result.Details["Warning"].ShouldContain("No nexus regions");

        harness.Handler.Requests.Count.ShouldBe(2);
        harness.Handler.Requests[0].Uri.ToString().ShouldBe("https://api.taxjar.com/v2/categories");
        harness.Handler.Requests[1].Uri.ToString().ShouldBe("https://api.taxjar.com/v2/nexus/regions");
    }

    [Fact]
    public async Task ValidateConfigurationAsync_WhenUnauthorized_ParsesTaxJarErrorJson()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.Unauthorized,
            """
            {
              "error": "Unauthorized",
              "detail": "Not authorized for route 'GET /v2/categories'",
              "status": 401
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig(apiToken: "bad_token"));

        var result = await harness.Provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("Unauthorized");
        result.ErrorMessage.ShouldContain("Not authorized");
    }

    [Fact]
    public async Task ValidateConfigurationAsync_WhenNetworkThrows_ReturnsInvalid()
    {
        using var harness = CreateHarness((_, _, _) => throw new HttpRequestException("DNS lookup failed"));
        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var result = await harness.Provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("DNS lookup failed");
    }

    #endregion

    #region CalculateOrderTaxAsync

    [Fact]
    public async Task CalculateOrderTaxAsync_WhenTaxExempt_ReturnsZeroTaxWithoutHttpCall()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var lineItemId = Guid.NewGuid();
        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            IsTaxExempt = true,
            ShippingAmount = 10m,
            LineItems =
            [
                new TaxableLineItem
                {
                    LineItemId = lineItemId,
                    Sku = "EXEMPT-1",
                    Name = "Widget",
                    Amount = 100m,
                    Quantity = 1
                }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(0m);
        result.ShippingTax.ShouldBe(0m);
        result.LineResults.ShouldHaveSingleItem();
        result.LineResults[0].LineItemId.ShouldBe(lineItemId);
        result.LineResults[0].TaxAmount.ShouldBe(0m);
        harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WhenNotConfigured_ReturnsFailed()
    {
        using var harness = CreateHarness();

        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            LineItems =
            [
                new TaxableLineItem { Sku = "SKU-1", Name = "Item", Amount = 50m, Quantity = 1 }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("not configured");
        harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WhenCountryCodeMissing_ReturnsFailed()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress(countryCode: null, regionCode: "CA"),
            CurrencyCode = "USD",
            LineItems =
            [
                new TaxableLineItem { Sku = "SKU-1", Name = "Item", Amount = 50m, Quantity = 1 }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("country code");
        harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_OnlyNonTaxableItemsAndZeroShipping_ShortCircuitsWithoutHttpCall()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            ShippingAmount = 0m,
            LineItems =
            [
                new TaxableLineItem
                {
                    Sku = "GIFT-CARD",
                    Name = "Gift Card",
                    Amount = 50m,
                    Quantity = 1,
                    IsTaxable = false
                }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(0m);
        result.ShippingTax.ShouldBe(0m);
        result.LineResults.ShouldHaveSingleItem();
        result.LineResults[0].IsTaxable.ShouldBeFalse();
        result.LineResults[0].TaxAmount.ShouldBe(0m);
        harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_StandardCalculation_MapsLinesPercentageRatesShippingAndJurisdiction()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "tax": {
                "order_total_amount": 110.00,
                "shipping": 10.00,
                "taxable_amount": 110.00,
                "amount_to_collect": 9.08,
                "rate": 0.0825,
                "has_nexus": true,
                "freight_taxable": true,
                "tax_source": "destination",
                "jurisdictions": {
                  "country": "US",
                  "state": "CA",
                  "county": "LOS ANGELES",
                  "city": "LOS ANGELES"
                },
                "breakdown": {
                  "taxable_amount": 110.00,
                  "tax_collectable": 9.08,
                  "combined_tax_rate": 0.0825,
                  "shipping": {
                    "taxable_amount": 10.00,
                    "tax_collectable": 0.83,
                    "combined_tax_rate": 0.0825
                  },
                  "line_items": [
                    {
                      "id": "0",
                      "taxable_amount": 100.00,
                      "tax_collectable": 8.25,
                      "combined_tax_rate": 0.0825
                    }
                  ]
                }
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var lineItemId = Guid.NewGuid();
        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA", "90001", "Los Angeles", "123 Main Street"),
            CurrencyCode = "USD",
            ShippingAmount = 10m,
            IsEstimate = false,
            LineItems =
            [
                new TaxableLineItem
                {
                    LineItemId = lineItemId,
                    Sku = "WIDGET-1",
                    Name = "Widget",
                    Amount = 50m,
                    Quantity = 2
                }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeTrue();
        result.IsEstimated.ShouldBeFalse();
        result.TotalTax.ShouldBe(9.08m);
        result.ShippingTax.ShouldBe(0.83m);
        result.LineResults.ShouldHaveSingleItem();

        var line = result.LineResults[0];
        line.LineItemId.ShouldBe(lineItemId);
        line.Sku.ShouldBe("WIDGET-1");
        line.TaxAmount.ShouldBe(8.25m);
        line.TaxRate.ShouldBe(8.25m);
        line.IsTaxable.ShouldBeTrue();
        line.TaxJurisdiction.ShouldBe("US/CA/LOS ANGELES/LOS ANGELES");

        harness.Handler.Requests.ShouldHaveSingleItem();
        var captured = harness.Handler.Requests[0];
        captured.Method.ShouldBe(HttpMethod.Post);
        captured.Uri.ToString().ShouldBe("https://api.sandbox.taxjar.com/v2/taxes");
        captured.AuthorizationHeader.ShouldBe("Bearer tj_sandbox_token_123");
        captured.ApiVersionHeader.ShouldBe("2022-01-24");

        using var doc = JsonDocument.Parse(captured.Body!);
        var root = doc.RootElement;
        root.GetProperty("from_country").GetString().ShouldBe("US");
        root.GetProperty("from_state").GetString().ShouldBe("CA");
        root.GetProperty("from_zip").GetString().ShouldBe("94111");
        root.GetProperty("from_city").GetString().ShouldBe("San Francisco");
        root.GetProperty("from_street").GetString().ShouldBe("600 Montgomery St");
        root.GetProperty("to_country").GetString().ShouldBe("US");
        root.GetProperty("to_state").GetString().ShouldBe("CA");
        root.GetProperty("to_zip").GetString().ShouldBe("90001");
        root.GetProperty("to_city").GetString().ShouldBe("Los Angeles");
        root.GetProperty("to_street").GetString().ShouldBe("123 Main Street");
        root.GetProperty("shipping").GetDecimal().ShouldBe(10m);

        var sentLines = root.GetProperty("line_items");
        sentLines.GetArrayLength().ShouldBe(1);
        sentLines[0].GetProperty("id").GetString().ShouldBe("0");
        sentLines[0].GetProperty("quantity").GetInt32().ShouldBe(2);
        sentLines[0].GetProperty("unit_price").GetDecimal().ShouldBe(50m);
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WithDuplicateSkus_CorrelatesByIndexId()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "tax": {
                "order_total_amount": 150.00,
                "shipping": 0.00,
                "taxable_amount": 150.00,
                "amount_to_collect": 14.00,
                "rate": 0.0933,
                "has_nexus": true,
                "freight_taxable": false,
                "breakdown": {
                  "taxable_amount": 150.00,
                  "tax_collectable": 14.00,
                  "combined_tax_rate": 0.0933,
                  "line_items": [
                    {
                      "id": "1",
                      "taxable_amount": 100.00,
                      "tax_collectable": 10.00,
                      "combined_tax_rate": 0.10
                    },
                    {
                      "id": "0",
                      "taxable_amount": 50.00,
                      "tax_collectable": 4.00,
                      "combined_tax_rate": 0.08
                    }
                  ]
                }
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            LineItems =
            [
                new TaxableLineItem { LineItemId = firstId, Sku = "DUP-SKU", Name = "First", Amount = 50m, Quantity = 1 },
                new TaxableLineItem { LineItemId = secondId, Sku = "DUP-SKU", Name = "Second", Amount = 100m, Quantity = 1 }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeTrue();
        result.LineResults.Count.ShouldBe(2);

        result.LineResults[0].LineItemId.ShouldBe(firstId);
        result.LineResults[0].TaxAmount.ShouldBe(4m);
        result.LineResults[0].TaxRate.ShouldBe(8m);

        result.LineResults[1].LineItemId.ShouldBe(secondId);
        result.LineResults[1].TaxAmount.ShouldBe(10m);
        result.LineResults[1].TaxRate.ShouldBe(10m);
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_TaxGroupMappingPrecedenceAndNonTaxable_FiltersAndMapsCorrectly()
    {
        var mappedGroupId = Guid.NewGuid();
        var unmappedGroupId = Guid.NewGuid();

        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "tax": {
                "order_total_amount": 300.00,
                "shipping": 0.00,
                "taxable_amount": 300.00,
                "amount_to_collect": 24.00,
                "rate": 0.08,
                "has_nexus": true,
                "freight_taxable": false,
                "breakdown": {
                  "taxable_amount": 300.00,
                  "tax_collectable": 24.00,
                  "combined_tax_rate": 0.08,
                  "line_items": [
                    { "id": "0", "taxable_amount": 100.00, "tax_collectable": 8.00, "combined_tax_rate": 0.08 },
                    { "id": "2", "taxable_amount": 100.00, "tax_collectable": 8.00, "combined_tax_rate": 0.08 },
                    { "id": "3", "taxable_amount": 100.00, "tax_collectable": 8.00, "combined_tax_rate": 0.08 }
                  ]
                }
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string>
        {
            ["taxGroupMappings"] = $"{{\"{mappedGroupId}\":\"20010\"}}",
            ["defaultTaxCode"] = "31000"
        }));

        var nonTaxableId = Guid.NewGuid();
        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            ShippingAmount = 0m,
            LineItems =
            [
                new TaxableLineItem { Sku = "MAPPED", Name = "Mapped", Amount = 100m, Quantity = 1, TaxGroupId = mappedGroupId, TaxCode = "99999" },
                new TaxableLineItem { LineItemId = nonTaxableId, Sku = "NONTAX", Name = "Exempt Gift", Amount = 50m, Quantity = 1, IsTaxable = false },
                new TaxableLineItem { Sku = "EXPLICIT", Name = "Explicit", Amount = 100m, Quantity = 1, TaxGroupId = unmappedGroupId, TaxCode = "40030" },
                new TaxableLineItem { Sku = "DEFAULT", Name = "Default", Amount = 100m, Quantity = 1, TaxGroupId = unmappedGroupId }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(24m);
        result.ShippingTax.ShouldBe(0m);
        result.LineResults.Count.ShouldBe(4);

        result.LineResults[0].TaxAmount.ShouldBe(8m);
        result.LineResults[1].LineItemId.ShouldBe(nonTaxableId);
        result.LineResults[1].TaxAmount.ShouldBe(0m);
        result.LineResults[1].TaxRate.ShouldBe(0m);
        result.LineResults[1].IsTaxable.ShouldBeFalse();
        result.LineResults[2].TaxAmount.ShouldBe(8m);
        result.LineResults[3].TaxAmount.ShouldBe(8m);

        using var doc = JsonDocument.Parse(harness.Handler.Requests[0].Body!);
        var sentLines = doc.RootElement.GetProperty("line_items");
        sentLines.GetArrayLength().ShouldBe(3);

        sentLines[0].GetProperty("id").GetString().ShouldBe("0");
        sentLines[0].GetProperty("product_tax_code").GetString().ShouldBe("20010");

        sentLines[1].GetProperty("id").GetString().ShouldBe("2");
        sentLines[1].GetProperty("product_tax_code").GetString().ShouldBe("40030");

        sentLines[2].GetProperty("id").GetString().ShouldBe("3");
        sentLines[2].GetProperty("product_tax_code").GetString().ShouldBe("31000");
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WhenFreightTaxableWithoutShippingBreakdown_ComputesResidualShippingTax()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "tax": {
                "order_total_amount": 110.00,
                "shipping": 10.00,
                "taxable_amount": 110.00,
                "amount_to_collect": 9.08,
                "rate": 0.0825,
                "has_nexus": true,
                "freight_taxable": true,
                "breakdown": {
                  "taxable_amount": 110.00,
                  "tax_collectable": 9.08,
                  "combined_tax_rate": 0.0825,
                  "line_items": [
                    {
                      "id": "0",
                      "taxable_amount": 100.00,
                      "tax_collectable": 8.25,
                      "combined_tax_rate": 0.0825
                    }
                  ]
                }
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            ShippingAmount = 10m,
            LineItems =
            [
                new TaxableLineItem { Sku = "SKU-1", Name = "Item", Amount = 100m, Quantity = 1 }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(9.08m);
        result.ShippingTax.ShouldBe(0.83m);
        result.LineResults.ShouldHaveSingleItem();
        result.LineResults[0].TaxAmount.ShouldBe(8.25m);
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WhenNoNexus_ReturnsZeroTaxSuccessfully()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "tax": {
                "order_total_amount": 100.00,
                "shipping": 0.00,
                "taxable_amount": 0.00,
                "amount_to_collect": 0.00,
                "rate": 0.0,
                "has_nexus": false,
                "freight_taxable": false,
                "jurisdictions": {
                  "country": "US",
                  "state": "OR"
                }
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "OR", "97201", "Portland"),
            CurrencyCode = "USD",
            LineItems =
            [
                new TaxableLineItem { Sku = "OR-1", Name = "Item", Amount = 100m, Quantity = 1 }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(0m);
        result.ShippingTax.ShouldBe(0m);
        result.LineResults.ShouldHaveSingleItem();
        result.LineResults[0].TaxAmount.ShouldBe(0m);
        result.LineResults[0].TaxRate.ShouldBe(0m);
        result.LineResults[0].TaxJurisdiction.ShouldBe("US/OR");
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WhenApiReturnsError_ReturnsFailedWithDetail()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.BadRequest,
            """
            {
              "error": "Bad Request",
              "detail": "to_zip '00000' is not a valid postal code",
              "status": "400"
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA", "00000"),
            CurrencyCode = "USD",
            LineItems =
            [
                new TaxableLineItem { Sku = "SKU-1", Name = "Item", Amount = 100m, Quantity = 1 }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("Bad Request");
        result.ErrorMessage.ShouldContain("to_zip");
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WhenNetworkThrows_ReturnsFailed()
    {
        using var harness = CreateHarness((_, _, _) => throw new HttpRequestException("Connection timed out"));
        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            LineItems =
            [
                new TaxableLineItem { Sku = "SKU-1", Name = "Item", Amount = 100m, Quantity = 1 }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("Connection timed out");
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WhenInvalidJsonReturned_ReturnsFailed()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            "{ not-valid-json")));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            LineItems =
            [
                new TaxableLineItem { Sku = "SKU-1", Name = "Item", Amount = 100m, Quantity = 1 }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("Invalid TaxJar response format");
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WithOriginAddressAndCustomerId_OverridesOriginAndPassesCustomerId()
    {
        var fxMock = new Mock<IExchangeRateCache>();
        fxMock.Setup(x => x.GetRateAsync("CAD", "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync(0.75m);

        using var harness = CreateHarness(
            (_, _, _) => Task.FromResult(JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "tax": {
                    "order_total_amount": 75.00,
                    "shipping": 0.00,
                    "taxable_amount": 75.00,
                    "amount_to_collect": 9.75,
                    "rate": 0.13,
                    "has_nexus": true,
                    "freight_taxable": false,
                    "breakdown": {
                      "taxable_amount": 75.00,
                      "tax_collectable": 9.75,
                      "line_items": [
                        {
                          "id": "0",
                          "taxable_amount": 75.00,
                          "gst_tax_rate": 0.05,
                          "gst": 3.75,
                          "pst_tax_rate": 0.08,
                          "pst": 6.00
                        }
                      ]
                    }
                  }
                }
                """)),
            fxMock.Object);

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var customerId = Guid.NewGuid();
        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("CA", "ON", "M5V 2H1", "Toronto"),
            OriginAddress = CreateAddress("CA", "BC", "V6B 1A1", "Vancouver", "100 Pacific Way"),
            CurrencyCode = "CAD",
            CustomerId = customerId,
            IsEstimate = true,
            LineItems = [new TaxableLineItem { Sku = "CA-1", Name = "Canadian Item", Amount = 100m, Quantity = 1 }]
        });

        result.Success.ShouldBeTrue();
        result.IsEstimated.ShouldBeFalse();
        // 9.75 USD / 0.75 = 13.00 CAD
        result.TotalTax.ShouldBe(13m);
        result.LineResults.ShouldHaveSingleItem();
        result.LineResults[0].TaxAmount.ShouldBe(13m);
        result.LineResults[0].TaxRate.ShouldBe(13m);

        using var doc = JsonDocument.Parse(harness.Handler.Requests[0].Body!);
        var root = doc.RootElement;
        root.GetProperty("from_country").GetString().ShouldBe("CA");
        root.GetProperty("from_state").GetString().ShouldBe("BC");
        root.GetProperty("from_zip").GetString().ShouldBe("V6B 1A1");
        root.GetProperty("customer_id").GetString().ShouldBe(customerId.ToString());
        // Outgoing amount converted from 100 CAD -> 75 USD
        root.GetProperty("line_items")[0].GetProperty("unit_price").GetDecimal().ShouldBe(75m);
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_NonUsdWithExchangeRate_ConvertsJpyToUsdAndTaxBackToJpy()
    {
        var fxMock = new Mock<IExchangeRateCache>();
        fxMock.Setup(x => x.GetRateAsync("JPY", "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync(1m / 150m);

        using var harness = CreateHarness(
            (_, _, _) => Task.FromResult(JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "tax": {
                    "order_total_amount": 110.00,
                    "shipping": 10.00,
                    "taxable_amount": 110.00,
                    "amount_to_collect": 11.00,
                    "rate": 0.10,
                    "has_nexus": true,
                    "freight_taxable": true,
                    "breakdown": {
                      "taxable_amount": 110.00,
                      "tax_collectable": 11.00,
                      "combined_tax_rate": 0.10,
                      "shipping": { "taxable_amount": 10.00, "tax_collectable": 1.00, "combined_tax_rate": 0.10 },
                      "line_items": [
                        { "id": "0", "taxable_amount": 100.00, "tax_collectable": 10.00, "combined_tax_rate": 0.10 }
                      ]
                    }
                  }
                }
                """)),
            fxMock.Object);

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "JPY",
            ShippingAmount = 1500m,
            LineItems = [new TaxableLineItem { Sku = "JPY-1", Name = "Camera", Amount = 15000m, Quantity = 1 }]
        });

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(1650m);
        result.ShippingTax.ShouldBe(150m);
        result.LineResults.ShouldHaveSingleItem();
        result.LineResults[0].TaxAmount.ShouldBe(1500m);

        using var doc = JsonDocument.Parse(harness.Handler.Requests[0].Body!);
        doc.RootElement.GetProperty("shipping").GetDecimal().ShouldBe(10m);
        doc.RootElement.GetProperty("line_items")[0].GetProperty("unit_price").GetDecimal().ShouldBe(100m);
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_NonUsdWithoutExchangeRate_FailsClosedWithoutHttpCall()
    {
        using var noCacheHarness = CreateHarness();
        await noCacheHarness.Provider.ConfigureAsync(CreateValidConfig());

        var noCacheResult = await noCacheHarness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("DE", null, "10115", "Berlin"),
            CurrencyCode = "EUR",
            LineItems = [new TaxableLineItem { Sku = "EU-1", Name = "Item", Amount = 100m, Quantity = 1 }]
        });

        noCacheResult.Success.ShouldBeFalse();
        noCacheResult.ErrorMessage.ShouldNotBeNull();
        noCacheResult.ErrorMessage.ShouldContain("USD");
        noCacheHarness.Handler.Requests.ShouldBeEmpty();

        var nullRateCache = new Mock<IExchangeRateCache>();
        nullRateCache.Setup(x => x.GetRateAsync("JPY", "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);
        using var nullRateHarness = CreateHarness(exchangeRateCache: nullRateCache.Object);
        await nullRateHarness.Provider.ConfigureAsync(CreateValidConfig());

        var nullRateResult = await nullRateHarness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("JP", null, "100-0001", "Tokyo"),
            CurrencyCode = "JPY",
            LineItems = [new TaxableLineItem { Sku = "JP-1", Name = "Item", Amount = 10000m, Quantity = 1 }]
        });

        nullRateResult.Success.ShouldBeFalse();
        nullRateResult.ErrorMessage.ShouldNotBeNull();
        nullRateResult.ErrorMessage.ShouldContain("JPY");
        nullRateHarness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_GrossShippingWithoutHomeTaxRate_DerivesNetWeightedRateAndPreservesQuantityPrecision()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "tax": {
                "order_total_amount": 843.33,
                "shipping": 10.00,
                "taxable_amount": 843.33,
                "amount_to_collect": 168.67,
                "rate": 0.20,
                "has_nexus": true,
                "freight_taxable": true,
                "breakdown": {
                  "taxable_amount": 843.33,
                  "tax_collectable": 168.67,
                  "shipping": { "taxable_amount": 10.00, "tax_collectable": 2.00, "combined_tax_rate": 0.20 },
                  "line_items": [
                    { "id": "0", "taxable_amount": 833.33, "tax_collectable": 166.67, "combined_tax_rate": 0.20 }
                  ]
                }
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var stdGroupId = Guid.NewGuid();
        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            HomeTaxRate = null,
            HomeTaxRatesByGroup = new Dictionary<Guid, decimal> { [stdGroupId] = 20m },
            ShippingAmount = 12.00m, // £12 gross @ 20% -> $10.00 net
            LineItems =
            [
                new TaxableLineItem
                {
                    Sku = "BULK-GROSS",
                    Name = "Bulk Gross Widget",
                    Amount = 10.00m,
                    Quantity = 100, // 10 / 1.20 = 8.333333 (NOT 8.33 which loses $0.33!)
                    TaxGroupId = stdGroupId,
                    IsTaxable = true
                }
            ]
        });

        result.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(harness.Handler.Requests[0].Body!);
        doc.RootElement.GetProperty("shipping").GetDecimal().ShouldBe(10.00m);
        doc.RootElement.GetProperty("line_items")[0].GetProperty("unit_price").GetDecimal().ShouldBe(8.333333m);
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_AuthoritativeTaxExemptWithCertificate_ShortCircuitsUnlessExplicitNonExempt()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "tax": {
                "order_total_amount": 100.00,
                "shipping": 0.00,
                "taxable_amount": 100.00,
                "amount_to_collect": 8.00,
                "rate": 0.08,
                "has_nexus": true,
                "freight_taxable": false,
                "breakdown": {
                  "taxable_amount": 100.00,
                  "tax_collectable": 8.00,
                  "line_items": [{ "id": "0", "taxable_amount": 100.00, "tax_collectable": 8.00, "combined_tax_rate": 0.08 }]
                }
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        // Authoritative (IsEstimate=false) with TaxExemptionNumber should still short-circuit without HTTP call
        var exemptResult = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            IsEstimate = false,
            IsTaxExempt = true,
            TaxExemptionNumber = "CERT-999",
            LineItems = [new TaxableLineItem { Sku = "SKU-1", Name = "Item", Amount = 100m, Quantity = 1 }]
        });

        exemptResult.Success.ShouldBeTrue();
        exemptResult.TotalTax.ShouldBe(0m);
        harness.Handler.Requests.ShouldBeEmpty();

        // Explicit taxjar:exemption_type = "non_exempt" bypasses short-circuit and calls TaxJar
        var nonExemptResult = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            IsEstimate = false,
            IsTaxExempt = true,
            TaxExemptionNumber = "CERT-999",
            ExtendedData = new Dictionary<string, string> { ["taxjar:exemption_type"] = "non_exempt" },
            LineItems = [new TaxableLineItem { Sku = "SKU-1", Name = "Item", Amount = 100m, Quantity = 1 }]
        });

        nonExemptResult.Success.ShouldBeTrue();
        nonExemptResult.TotalTax.ShouldBe(8m);
        harness.Handler.Requests.ShouldHaveSingleItem();
        using var doc = JsonDocument.Parse(harness.Handler.Requests[0].Body!);
        doc.RootElement.GetProperty("exemption_type").GetString().ShouldBe("non_exempt");
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WhenRateLimited429_FormatsRetryAfterGuidance()
    {
        using var harness = CreateHarness((_, _, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{ "error": "Too Many Requests", "detail": "Rate limit exceeded" }""", Encoding.UTF8, "application/json")
            };
            resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
            return Task.FromResult(resp);
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            LineItems = [new TaxableLineItem { Sku = "SKU-1", Name = "Item", Amount = 100m, Quantity = 1 }]
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("429");
        result.ErrorMessage.ShouldContain("12s");
    }

    /// <summary>After a refusal nothing is recorded. After a server error or a time-out nobody knows.</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.RequestTimeout, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public async Task LifecycleOperations_OnlyAClientErrorIsARefusal(HttpStatusCode status, bool isRefused)
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(status, """{ "error": "Error", "detail": "No." }""")));
        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string> { ["recordTransactions"] = "true" }));

        TaxTransactionLifecycleResult[] results =
        [
            await harness.Provider.CommitTransactionAsync(new TaxTransactionCommitRequest
            {
                InvoiceId = Guid.NewGuid(),
                InvoiceNumber = "INV-9",
                TransactionId = "INV-9",
                CurrencyCode = "USD",
                ShippingAddress = CreateAddress("US", "CA")
            }),
            await harness.Provider.VoidTransactionAsync(new TaxTransactionVoidRequest
            {
                InvoiceId = Guid.NewGuid(),
                InvoiceNumber = "INV-9",
                TransactionId = "INV-9"
            }),
            await harness.Provider.RefundTransactionAsync(new TaxTransactionRefundRequest
            {
                InvoiceId = Guid.NewGuid(),
                InvoiceNumber = "INV-9",
                OriginalTransactionId = "INV-9",
                RefundReference = "INV-9-refund-1",
                CurrencyCode = "USD",
                RefundAmount = 25m,
                OriginalInvoiceTotal = 100m,
                ShippingAddress = CreateAddress("US", "CA")
            })
        ];

        results.ShouldAllBe(r => !r.Success && r.IsRefused == isRefused);
    }

    [Fact]
    public async Task LifecycleOperations_WhenRecordTransactionsEnabled_ReportsOrdersUpsertDeletesAndRefunds()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v2/transactions/orders")
            {
                return Task.FromResult(JsonResponse(
                    HttpStatusCode.UnprocessableEntity,
                    """{ "error": "Unprocessable Entity", "detail": "transaction_id already exists" }"""));
            }

            if (req.Method == HttpMethod.Put && req.RequestUri!.AbsolutePath == "/v2/transactions/orders/INV-2026-1")
            {
                return Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """{ "order": { "transaction_id": "INV-2026-1" } }"""));
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v2/transactions/refunds")
            {
                return Task.FromResult(JsonResponse(
                    HttpStatusCode.Created,
                    """{ "refund": { "transaction_id": "INV-2026-1-ref" } }"""));
            }

            if (req.Method == HttpMethod.Delete && req.RequestUri!.AbsolutePath == "/v2/transactions/orders/INV-2026-1")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            throw new InvalidOperationException($"Unexpected TaxJar request: {req.Method} {req.RequestUri}");
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string>
        {
            ["recordTransactions"] = "true"
        }));

        // Period in invoice number is replaced with '-' per TaxJar v2 transaction_id rules.
        var commit = await harness.Provider.CommitTransactionAsync(new TaxTransactionCommitRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV.2026.1",
            CurrencyCode = "USD",
            SubTotal = 100m,
            ShippingAmount = 10m,
            TotalTax = 9.08m,
            ShippingAddress = CreateAddress("US", "CA")
        });

        commit.Success.ShouldBeTrue();
        commit.Skipped.ShouldBeFalse();
        commit.TransactionId.ShouldBe("INV-2026-1");

        // Verify PUT upsert fallback happened with amount = subtotal + shipping (excluding tax)
        harness.Handler.Requests.Count.ShouldBe(2);
        using (var putDoc = JsonDocument.Parse(harness.Handler.Requests[1].Body!))
        {
            putDoc.RootElement.GetProperty("amount").GetDecimal().ShouldBe(110m);
            putDoc.RootElement.GetProperty("shipping").GetDecimal().ShouldBe(10m);
            putDoc.RootElement.GetProperty("sales_tax").GetDecimal().ShouldBe(9.08m);
        }

        // Refund sends negative values
        var refund = await harness.Provider.RefundTransactionAsync(new TaxTransactionRefundRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV.2026.1",
            OriginalTransactionId = "INV-2026-1",
            RefundReference = "INV.2026.1.ref",
            CurrencyCode = "USD",
            RefundAmount = 54.54m,
            RefundTaxAmount = 4.54m,
            RefundShippingAmount = 5m,
            ShippingAddress = CreateAddress("US", "CA")
        });

        refund.Success.ShouldBeTrue();
        refund.TransactionId.ShouldBe("INV-2026-1-ref");

        using (var refundDoc = JsonDocument.Parse(harness.Handler.Requests[2].Body!))
        {
            refundDoc.RootElement.GetProperty("transaction_reference_id").GetString().ShouldBe("INV-2026-1");
            refundDoc.RootElement.GetProperty("amount").GetDecimal().ShouldBe(-50m);
            refundDoc.RootElement.GetProperty("shipping").GetDecimal().ShouldBe(-5m);
            refundDoc.RootElement.GetProperty("sales_tax").GetDecimal().ShouldBe(-4.54m);
        }

        // Delete 404 is treated as idempotent success
        var voided = await harness.Provider.VoidTransactionAsync(new TaxTransactionVoidRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV.2026.1",
            TransactionId = "INV-2026-1"
        });

        voided.Success.ShouldBeTrue();
        voided.Skipped.ShouldBeFalse();
    }

    /// <summary>TaxJar records the tax that it is told. Its own calculation is only there to compare.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitTransactionAsync_TaxCollectedWithoutTaxJar_RecordsWhatWasPaid(bool canCalculate)
    {
        using var harness = CreateHarness((req, _, _) => Task.FromResult(req.RequestUri!.AbsolutePath == "/v2/taxes"
            ? canCalculate
                ? JsonResponse(HttpStatusCode.OK, """{ "tax": { "order_total_amount": 25.00, "shipping": 5.00, "taxable_amount": 25.00, "amount_to_collect": 2.27, "rate": 0.09, "has_nexus": true, "freight_taxable": true } }""")
                : JsonResponse(HttpStatusCode.BadRequest, """{ "status": 400, "error": "Bad Request", "detail": "No." }""")
            : JsonResponse(HttpStatusCode.Created, """{ "order": { "transaction_id": "INV-7001" } }""")));
        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string> { ["recordTransactions"] = "true" }));

        var result = await harness.Provider.CommitTransactionAsync(CreateCollectedSale());

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.ProviderTax.ShouldBe(canCalculate ? 2.27m : null);
        var order = harness.Handler.Requests.Single(r => r.Uri.AbsolutePath == "/v2/transactions/orders");
        using var doc = JsonDocument.Parse(order.Body!);
        doc.RootElement.GetProperty("amount").GetDecimal().ShouldBe(25m);
        doc.RootElement.GetProperty("sales_tax").GetDecimal().ShouldBe(2.5m);
    }

    private static TaxTransactionCommitRequest CreateCollectedSale() =>
        new()
        {
            InvoiceId = Guid.Parse("0d6b2f0a-3c1e-4f62-9a53-6a0b1c2d3e4f"),
            InvoiceNumber = "INV-7001",
            TransactionDateUtc = new DateTime(2026, 5, 4, 0, 0, 0, DateTimeKind.Utc),
            CurrencyCode = "USD",
            SubTotal = 20m,
            ShippingAmount = 5m,
            TotalTax = 2.5m,
            IsTaxCollectedWithoutProvider = true,
            LineItems =
            [
                new TaxTransactionLifecycleLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    Sku = "COFFEE",
                    Name = "Coffee",
                    Quantity = 2,
                    UnitPrice = 10m,
                    TaxAmount = 2m,
                    TaxGroupId = Guid.NewGuid(),
                    IsTaxable = true
                }
            ],
            ShippingAddress = CreateAddress("US", "CA")
        };

    [Fact]
    public async Task CommitAndRefundTransactionAsync_SerializesLineDiscountsClampsRefundShippingHandles422AndConvertsNonUsd()
    {
        var fxMock = new Mock<IExchangeRateCache>();
        fxMock.Setup(x => x.GetRateAsync("EUR", "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync(1.10m);

        var refundCallCount = 0;
        using var harness = CreateHarness(
            (req, _, _) =>
            {
                if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v2/transactions/orders")
                {
                    return Task.FromResult(JsonResponse(
                        HttpStatusCode.Created,
                        """{ "order": { "transaction_id": "INV-EUR-1" } }"""));
                }

                if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v2/transactions/refunds")
                {
                    refundCallCount++;
                    if (refundCallCount == 2)
                    {
                        return Task.FromResult(JsonResponse(
                            HttpStatusCode.UnprocessableEntity,
                            """{ "error": "Unprocessable Entity", "detail": "transaction_id already exists" }"""));
                    }

                    return Task.FromResult(JsonResponse(
                        HttpStatusCode.Created,
                        """{ "refund": { "transaction_id": "INV-EUR-1-ref" } }"""));
                }

                throw new InvalidOperationException($"Unexpected TaxJar request: {req.Method} {req.RequestUri}");
            },
            fxMock.Object);

        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string>
        {
            ["recordTransactions"] = "true"
        }));

        var commit = await harness.Provider.CommitTransactionAsync(new TaxTransactionCommitRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-EUR-1",
            CurrencyCode = "EUR",
            SubTotal = 80m,
            ShippingAmount = 10m,
            TotalTax = 18m,
            ShippingAddress = CreateAddress("DE", null, "10115", "Berlin"),
            LineItems =
            [
                new TaxTransactionLifecycleLineItem
                {
                    Sku = "SKU-DISC",
                    Name = "Discounted Widget",
                    Quantity = 1,
                    UnitPrice = 100m,
                    Discount = 20m,
                    TaxAmount = 16m
                }
            ]
        });

        commit.Success.ShouldBeTrue();
        using (var commitDoc = JsonDocument.Parse(harness.Handler.Requests[0].Body!))
        {
            // EUR -> USD at 1.10: subTotal 88 + shipping 11 = 99, tax = 19.80, unit_price = 110, discount = 22
            commitDoc.RootElement.GetProperty("amount").GetDecimal().ShouldBe(99m);
            commitDoc.RootElement.GetProperty("shipping").GetDecimal().ShouldBe(11m);
            commitDoc.RootElement.GetProperty("sales_tax").GetDecimal().ShouldBe(19.80m);
            var line = commitDoc.RootElement.GetProperty("line_items")[0];
            line.GetProperty("unit_price").GetDecimal().ShouldBe(110m);
            line.GetProperty("discount").GetDecimal().ShouldBe(22m);
            line.GetProperty("sales_tax").GetDecimal().ShouldBe(17.60m);
        }

        // Refund where RefundShippingAmount (15) exceeds netRefundAmount (10 - 2 = 8) must clamp |shipping| <= |amount|
        var refund = await harness.Provider.RefundTransactionAsync(new TaxTransactionRefundRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-EUR-1",
            OriginalTransactionId = "INV-EUR-1",
            RefundReference = "INV-EUR-1-ref",
            CurrencyCode = "EUR",
            RefundAmount = 10m,
            RefundTaxAmount = 2m,
            RefundShippingAmount = 15m,
            ShippingAddress = CreateAddress("DE", null, "10115", "Berlin")
        });

        refund.Success.ShouldBeTrue();
        using (var refundDoc = JsonDocument.Parse(harness.Handler.Requests[1].Body!))
        {
            // Net refund = 8 EUR * 1.10 = 8.80 USD; shipping clamped from 16.50 USD down to 8.80 USD
            refundDoc.RootElement.GetProperty("amount").GetDecimal().ShouldBe(-8.80m);
            refundDoc.RootElement.GetProperty("shipping").GetDecimal().ShouldBe(-8.80m);
            refundDoc.RootElement.GetProperty("sales_tax").GetDecimal().ShouldBe(-2.20m);
        }

        // Retry returning HTTP 422 "already exists" is treated as idempotent success
        var retryRefund = await harness.Provider.RefundTransactionAsync(new TaxTransactionRefundRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-EUR-1",
            OriginalTransactionId = "INV-EUR-1",
            RefundReference = "INV-EUR-1-ref",
            CurrencyCode = "EUR",
            RefundAmount = 10m,
            RefundTaxAmount = 2m,
            RefundShippingAmount = 5m,
            ShippingAddress = CreateAddress("DE", null, "10115", "Berlin")
        });

        retryRefund.Success.ShouldBeTrue();
        retryRefund.TransactionId.ShouldBe("INV-EUR-1-ref");
    }

    #endregion

    #region Shipping Tax Configuration

    [Fact]
    public async Task GetShippingTaxConfigurationAsync_ReturnsProviderCalculated()
    {
        using var provider = new TaxJarTaxProvider(CreateCurrencyService());

        var result = await provider.GetShippingTaxConfigurationAsync("US", "CA");

        result.Mode.ShouldBe(ShippingTaxMode.ProviderCalculated);
        result.Rate.ShouldBeNull();
    }

    #endregion

    private sealed class ProviderHarness(
        TaxJarTaxProvider provider,
        StubHttpMessageHandler handler,
        HttpClient httpClient) : IDisposable
    {
        public TaxJarTaxProvider Provider { get; } = provider;
        public StubHttpMessageHandler Handler { get; } = handler;
        public HttpClient HttpClient { get; } = httpClient;

        public void Dispose()
        {
            Provider.Dispose();
            HttpClient.Dispose();
            Handler.Dispose();
        }
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri Uri,
        string? AuthorizationHeader,
        string? ApiVersionHeader,
        string AcceptHeader,
        string? Body);

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>>? responder) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;

            var apiVersion = request.Headers.TryGetValues("x-api-version", out var values)
                ? values.FirstOrDefault()
                : null;

            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri!,
                request.Headers.Authorization?.ToString(),
                apiVersion,
                request.Headers.Accept.ToString(),
                body));

            if (responder != null)
            {
                return await responder(request, body, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        }
    }
}
