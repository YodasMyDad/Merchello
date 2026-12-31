using System.Globalization;
using System.Net;
using System.Text;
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

public class StripeTaxProviderTests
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
        Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>>? responder = null)
    {
        var handler = new StubHttpMessageHandler(responder);
        var httpClient = new HttpClient(handler);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("StripeTax")).Returns(httpClient);

        var provider = new StripeTaxProvider(CreateCurrencyService(), factoryMock.Object);
        return new ProviderHarness(provider, handler, httpClient, factoryMock);
    }

    private static TaxProviderConfiguration CreateValidConfig(
        string apiKey = "sk_test_1234567890",
        Dictionary<string, string>? overrides = null)
    {
        var values = new Dictionary<string, string>
        {
            ["apiKey"] = apiKey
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
        string? line1 = "123 Main Street",
        string? line2 = null)
    {
        var address = AddressFactory.CreateFromFormData(
            firstName: "Test",
            lastName: "Customer",
            address1: line1 ?? string.Empty,
            address2: line2,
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

    private static Dictionary<string, string> ParseFormBody(string? body)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(body))
        {
            return result;
        }

        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx < 0)
            {
                result[Uri.UnescapeDataString(pair.Replace('+', ' '))] = string.Empty;
                continue;
            }

            var key = Uri.UnescapeDataString(pair[..idx].Replace('+', ' '));
            var value = Uri.UnescapeDataString(pair[(idx + 1)..].Replace('+', ' '));
            result[key] = value;
        }

        return result;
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
        using var provider = new StripeTaxProvider(CreateCurrencyService());

        provider.Metadata.Alias.ShouldBe("stripe-tax");
        provider.Metadata.DisplayName.ShouldBe("Stripe Tax");
        provider.Metadata.Icon.ShouldBe("icon-cloud");
        provider.Metadata.IconSvg.ShouldBe(ProviderBrandLogoCatalog.Stripe);
        provider.Metadata.SupportsRealTimeCalculation.ShouldBeTrue();
        provider.Metadata.RequiresApiCredentials.ShouldBeTrue();
        provider.Metadata.Description.ShouldNotBeNullOrWhiteSpace();
        provider.Metadata.SetupInstructions.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task GetConfigurationFieldsAsync_ReturnsExpectedModalSupportedFields()
    {
        using var provider = new StripeTaxProvider(CreateCurrencyService());

        var fields = (await provider.GetConfigurationFieldsAsync()).ToList();

        fields.Count.ShouldBe(6);
        fields.ShouldAllBe(f => ModalSupportedFieldTypes.Contains(f.FieldType));
        fields.Any(f => f.Key == "taxBehavior").ShouldBeFalse();

        var apiKey = fields.Single(f => f.Key == "apiKey");
        apiKey.FieldType.ShouldBe(ConfigurationFieldType.Password);
        apiKey.IsSensitive.ShouldBeTrue();
        apiKey.IsRequired.ShouldBeTrue();

        var mappings = fields.Single(f => f.Key == "taxGroupMappings");
        mappings.FieldType.ShouldBe(ConfigurationFieldType.TaxGroupMapping);
        mappings.IsRequired.ShouldBeFalse();
        mappings.Placeholder.ShouldBe("txcd_99999999");

        var defaultTaxCode = fields.Single(f => f.Key == "defaultTaxCode");
        defaultTaxCode.FieldType.ShouldBe(ConfigurationFieldType.Text);
        defaultTaxCode.IsRequired.ShouldBeFalse();
        defaultTaxCode.DefaultValue.ShouldBe("txcd_99999999");
        defaultTaxCode.Placeholder.ShouldBe("txcd_99999999");

        var shippingTaxCode = fields.Single(f => f.Key == "shippingTaxCode");
        shippingTaxCode.FieldType.ShouldBe(ConfigurationFieldType.Text);
        shippingTaxCode.IsRequired.ShouldBeFalse();
        shippingTaxCode.DefaultValue.ShouldBe("txcd_92010001");
        shippingTaxCode.Placeholder.ShouldBe("txcd_92010001");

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
    public async Task ConfigureAsync_WithPublishableKey_RecordsValidationErrorAndRejects()
    {
        using var harness = CreateHarness();

        await harness.Provider.ConfigureAsync(CreateValidConfig("pk_test_123456"));

        var validation = await harness.Provider.ValidateConfigurationAsync();
        validation.IsValid.ShouldBeFalse();
        validation.ErrorMessage.ShouldNotBeNull();
        validation.ErrorMessage.ShouldContain("publishable");
        harness.Handler.Requests.ShouldBeEmpty();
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
    public async Task ConfigureAsync_WithMissingApiKey_DoesNotThrowAndRecordsError()
    {
        using var harness = CreateHarness();

        await harness.Provider.ConfigureAsync(new TaxProviderConfiguration(new Dictionary<string, string>
        {
            ["apiKey"] = "   "
        }));

        var validation = await harness.Provider.ValidateConfigurationAsync();
        validation.IsValid.ShouldBeFalse();
        validation.ErrorMessage.ShouldNotBeNull();
        validation.ErrorMessage.ShouldContain("API key");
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
    public async Task ValidateConfigurationAsync_WhenActiveWithTestKey_ReturnsValidWithDetails()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/tax/registrations")
            {
                return Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """
                    {
                      "object": "list",
                      "has_more": false,
                      "data": [
                        { "id": "taxreg_1", "object": "tax.registration", "country": "US", "status": "active" },
                        { "id": "taxreg_2", "object": "tax.registration", "country": "GB", "status": "active" }
                      ]
                    }
                    """));
            }

            return Task.FromResult(JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "object": "tax.settings",
                  "status": "active",
                  "livemode": false,
                  "head_office": {
                    "address": {
                      "country": "US",
                      "state": "CA",
                      "city": "San Francisco",
                      "postal_code": "94111",
                      "line1": "354 Oyster Point Blvd"
                    }
                  }
                }
                """));
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig("sk_test_abc123"));

        var result = await harness.Provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeTrue();
        result.Details.ShouldNotBeNull();
        result.Details!["Status"].ShouldBe("active");
        result.Details["HeadOfficeCountry"].ShouldBe("US");
        result.Details["Mode"].ShouldBe("Test");
        result.Details["ActiveRegistrations"].ShouldBe("2");
        result.Details["RegisteredCountries"].ShouldBe("GB, US");

        harness.Handler.Requests.Count.ShouldBe(2);
        harness.Handler.Requests[0].Method.ShouldBe(HttpMethod.Get);
        harness.Handler.Requests[0].Uri.AbsolutePath.ShouldBe("/v1/tax/settings");
        harness.Handler.Requests[0].AuthorizationHeader.ShouldBe("Bearer sk_test_abc123");
        harness.Handler.Requests[1].Uri.AbsolutePath.ShouldBe("/v1/tax/registrations");
    }

    [Fact]
    public async Task ValidateConfigurationAsync_WhenZeroActiveRegistrations_ReturnsValidWithWarning()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/tax/registrations")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{ "object": "list", "has_more": false, "data": [] }"""));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{ "object": "tax.settings", "status": "active" }"""));
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig("sk_test_abc123"));

        var result = await harness.Provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeTrue();
        result.Details.ShouldNotBeNull();
        result.Details!["ActiveRegistrations"].ShouldBe("0");
        result.Details["Warning"].ShouldContain("No active Stripe Tax registrations");
    }

    [Fact]
    public async Task ValidateConfigurationAsync_WhenRestrictedKeyCannotListRegistrations_StillReturnsValid()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/tax/registrations")
            {
                return Task.FromResult(JsonResponse(
                    HttpStatusCode.Forbidden,
                    """{ "error": { "message": "Restricted key lacks tax_registrations:read", "type": "invalid_request_error" } }"""));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{ "object": "tax.settings", "status": "active" }"""));
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig("rk_test_restricted"));

        var result = await harness.Provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeTrue();
        result.Details.ShouldNotBeNull();
        result.Details!["Status"].ShouldBe("active");
        result.Details["Mode"].ShouldBe("Test");
    }

    [Fact]
    public async Task ValidateConfigurationAsync_WhenActiveWithLiveKey_ReportsLiveMode()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "object": "tax.settings",
              "status": "active",
              "livemode": true,
              "head_office": {
                "address": {
                  "country": "GB"
                }
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig("sk_live_prod123"));

        var result = await harness.Provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeTrue();
        result.Details.ShouldNotBeNull();
        result.Details!["Mode"].ShouldBe("Live");
        result.Details["HeadOfficeCountry"].ShouldBe("GB");
    }

    [Fact]
    public async Task ValidateConfigurationAsync_WhenStatusPending_ReturnsInvalidWithGuidance()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "object": "tax.settings",
              "status": "pending",
              "livemode": false,
              "head_office": null,
              "status_details": {
                "pending": {
                  "missing_fields": ["head_office"]
                }
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var result = await harness.Provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("pending");
        result.ErrorMessage.ShouldContain("head_office");
    }

    [Fact]
    public async Task ValidateConfigurationAsync_WhenStripeReturnsApiError_ReturnsInvalid()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.Unauthorized,
            """
            {
              "error": {
                "message": "Invalid API Key provided: sk_test_bad",
                "type": "invalid_request_error"
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig("sk_test_bad"));

        var result = await harness.Provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("Invalid API Key provided");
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
                    Quantity = 2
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
    public async Task CalculateOrderTaxAsync_EmptyLineItemsAndZeroShipping_ReturnsZeroTaxWithoutHttpCall()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            ShippingAmount = 0m,
            LineItems = []
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(0m);
        result.ShippingTax.ShouldBe(0m);
        result.LineResults.ShouldBeEmpty();
        harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_StandardCalculation_MapsLinesShippingRatesAndJurisdiction()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "taxcalc_12345",
              "object": "tax.calculation",
              "amount_total": 11908,
              "currency": "usd",
              "livemode": false,
              "tax_amount_exclusive": 908,
              "tax_amount_inclusive": 0,
              "shipping_cost": {
                "amount": 1000,
                "amount_tax": 83,
                "tax_behavior": "exclusive",
                "tax_code": "txcd_92010001"
              },
              "line_items": {
                "object": "list",
                "has_more": false,
                "data": [
                  {
                    "id": "tax_li_1",
                    "object": "tax.calculation_line_item",
                    "amount": 10000,
                    "amount_tax": 825,
                    "quantity": 2,
                    "reference": "0",
                    "tax_behavior": "exclusive",
                    "tax_code": "txcd_99999999",
                    "tax_breakdown": [
                      {
                        "amount": 600,
                        "taxable_amount": 10000,
                        "sourcing": "destination",
                        "taxability_reason": "standard_rated",
                        "jurisdiction": {
                          "country": "US",
                          "state": "CA",
                          "display_name": "California",
                          "level": "state"
                        },
                        "tax_rate_details": {
                          "display_name": "Sales Tax",
                          "percentage_decimal": "6.0",
                          "tax_type": "sales_tax"
                        }
                      },
                      {
                        "amount": 225,
                        "taxable_amount": 10000,
                        "sourcing": "destination",
                        "taxability_reason": "standard_rated",
                        "jurisdiction": {
                          "country": "US",
                          "state": "CA",
                          "display_name": "Los Angeles County",
                          "level": "county"
                        },
                        "tax_rate_details": {
                          "display_name": "County Sales Tax",
                          "percentage_decimal": "2.25",
                          "tax_type": "sales_tax"
                        }
                      }
                    ]
                  }
                ]
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var lineItemId = Guid.NewGuid();
        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA", "90001", "Los Angeles", "123 Main Street", "Suite 4"),
            CurrencyCode = "USD",
            ShippingAmount = 10m,
            IsEstimate = false,
            TransactionDate = DateTime.UtcNow.AddDays(-1),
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
        result.TransactionId.ShouldBe("taxcalc_12345");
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
        line.TaxJurisdiction.ShouldBe("US-CA");

        harness.Handler.Requests.ShouldHaveSingleItem();
        harness.Handler.Requests[0].Method.ShouldBe(HttpMethod.Post);
        harness.Handler.Requests[0].Uri.AbsolutePath.ShouldBe("/v1/tax/calculations");

        var form = ParseFormBody(harness.Handler.Requests[0].Body);
        form["currency"].ShouldBe("usd");
        form["expand[0]"].ShouldBe("line_items");
        form["customer_details[address][line1]"].ShouldBe("123 Main Street");
        form["customer_details[address][line2]"].ShouldBe("Suite 4");
        form["customer_details[address][city]"].ShouldBe("Los Angeles");
        form["customer_details[address][state]"].ShouldBe("CA");
        form["customer_details[address][postal_code]"].ShouldBe("90001");
        form["customer_details[address][country]"].ShouldBe("US");
        form["customer_details[address_source]"].ShouldBe("shipping");
        form["customer_details[taxability_override]"].ShouldBe("none");
        form["line_items[0][amount]"].ShouldBe("10000");
        form["line_items[0][quantity]"].ShouldBe("2");
        form["line_items[0][reference]"].ShouldBe("0");
        form["line_items[0][tax_behavior]"].ShouldBe("exclusive");
        form["line_items[0][tax_code]"].ShouldBe("txcd_99999999");
        form["shipping_cost[amount]"].ShouldBe("1000");
        form["shipping_cost[tax_behavior]"].ShouldBe("exclusive");
        form["shipping_cost[tax_code]"].ShouldBe("txcd_92010001");
        form.ContainsKey("tax_date").ShouldBeTrue();
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WithDuplicateSkus_CorrelatesByReferenceIndex()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "taxcalc_dup",
              "object": "tax.calculation",
              "currency": "usd",
              "tax_amount_exclusive": 1400,
              "tax_amount_inclusive": 0,
              "line_items": {
                "object": "list",
                "has_more": false,
                "data": [
                  {
                    "id": "tax_li_second",
                    "object": "tax.calculation_line_item",
                    "amount": 10000,
                    "amount_tax": 1000,
                    "quantity": 1,
                    "reference": "1",
                    "tax_behavior": "exclusive",
                    "tax_code": "txcd_99999999"
                  },
                  {
                    "id": "tax_li_first",
                    "object": "tax.calculation_line_item",
                    "amount": 5000,
                    "amount_tax": 400,
                    "quantity": 1,
                    "reference": "0",
                    "tax_behavior": "exclusive",
                    "tax_code": "txcd_99999999"
                  }
                ]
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
    public async Task CalculateOrderTaxAsync_TaxCodePrecedenceAndNonTaxable_AppliesCorrectCodes()
    {
        var mappedGroupId = Guid.NewGuid();
        var unmappedGroupId = Guid.NewGuid();

        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "taxcalc_codes",
              "object": "tax.calculation",
              "currency": "usd",
              "tax_amount_exclusive": 300,
              "tax_amount_inclusive": 0,
              "line_items": {
                "object": "list",
                "has_more": false,
                "data": [
                  { "id": "li_0", "object": "tax.calculation_line_item", "amount": 1000, "amount_tax": 100, "quantity": 1, "reference": "0", "tax_behavior": "exclusive", "tax_code": "txcd_20030000" },
                  { "id": "li_1", "object": "tax.calculation_line_item", "amount": 1000, "amount_tax": 100, "quantity": 1, "reference": "1", "tax_behavior": "exclusive", "tax_code": "txcd_10000000" },
                  { "id": "li_2", "object": "tax.calculation_line_item", "amount": 1000, "amount_tax": 100, "quantity": 1, "reference": "2", "tax_behavior": "exclusive", "tax_code": "txcd_30011000" },
                  { "id": "li_3", "object": "tax.calculation_line_item", "amount": 1000, "amount_tax": 0, "quantity": 1, "reference": "3", "tax_behavior": "exclusive", "tax_code": "txcd_00000000" }
                ]
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string>
        {
            ["taxGroupMappings"] = $"{{\"{mappedGroupId}\":\"txcd_20030000\"}}",
            ["defaultTaxCode"] = "txcd_30011000",
            ["shippingTaxCode"] = "txcd_92010099"
        }));

        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            ShippingAmount = 0m,
            LineItems =
            [
                new TaxableLineItem { Sku = "MAPPED", Name = "Mapped", Amount = 10m, Quantity = 1, TaxGroupId = mappedGroupId, TaxCode = "txcd_ignored" },
                new TaxableLineItem { Sku = "EXPLICIT", Name = "Explicit", Amount = 10m, Quantity = 1, TaxGroupId = unmappedGroupId, TaxCode = "txcd_10000000" },
                new TaxableLineItem { Sku = "DEFAULT", Name = "Default", Amount = 10m, Quantity = 1, TaxGroupId = unmappedGroupId },
                new TaxableLineItem { Sku = "NONTAX", Name = "NonTaxable", Amount = 10m, Quantity = 1, TaxGroupId = mappedGroupId, IsTaxable = false }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeTrue();
        result.LineResults[3].IsTaxable.ShouldBeFalse();
        result.LineResults[3].TaxAmount.ShouldBe(0m);
        result.LineResults[3].TaxRate.ShouldBe(0m);

        var form = ParseFormBody(harness.Handler.Requests[0].Body);
        form["line_items[0][tax_code]"].ShouldBe("txcd_20030000");
        form["line_items[1][tax_code]"].ShouldBe("txcd_10000000");
        form["line_items[2][tax_code]"].ShouldBe("txcd_30011000");
        form["line_items[3][tax_code]"].ShouldBe("txcd_00000000");
        form.Keys.Any(k => k.StartsWith("shipping_cost", StringComparison.Ordinal)).ShouldBeFalse();
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_AlwaysSendsExclusiveTaxBehaviorAndUsesTaxAmountExclusive()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "taxcalc_excl",
              "object": "tax.calculation",
              "currency": "gbp",
              "tax_amount_exclusive": 2200,
              "tax_amount_inclusive": 500,
              "shipping_cost": {
                "amount": 1000,
                "amount_tax": 200,
                "tax_behavior": "exclusive",
                "tax_code": "txcd_92010001"
              },
              "line_items": {
                "object": "list",
                "has_more": false,
                "data": [
                  {
                    "id": "li_excl",
                    "object": "tax.calculation_line_item",
                    "amount": 10000,
                    "amount_tax": 2000,
                    "quantity": 1,
                    "reference": "0",
                    "tax_behavior": "exclusive",
                    "tax_code": "txcd_99999999"
                  }
                ]
              }
            }
            """)));

        // Even if a legacy saved configuration contains taxBehavior = "inclusive",
        // StripeTaxProvider must always calculate exclusive tax to prevent double taxation.
        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string>
        {
            ["taxBehavior"] = "inclusive"
        }));

        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("GB", null, "SW1A 1AA", "London", "10 Downing St"),
            CurrencyCode = "GBP",
            ShippingAmount = 10m,
            LineItems =
            [
                new TaxableLineItem { Sku = "UK-1", Name = "UK Product", Amount = 100m, Quantity = 1 }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(22m);
        result.ShippingTax.ShouldBe(2m);
        result.LineResults.ShouldHaveSingleItem();
        result.LineResults[0].TaxAmount.ShouldBe(20m);
        result.LineResults[0].TaxRate.ShouldBe(20m);

        var form = ParseFormBody(harness.Handler.Requests[0].Body);
        form["line_items[0][tax_behavior]"].ShouldBe("exclusive");
        form["shipping_cost[tax_behavior]"].ShouldBe("exclusive");
    }

    [Fact]
    public async Task HttpClientFactory_CreatesClientPerRequestRatherThanCachingInConfigureAsync()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/tax/settings")
            {
                return Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """{ "object": "tax.settings", "status": "active" }"""));
            }

            return Task.FromResult(JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "id": "taxcalc_fresh",
                  "object": "tax.calculation",
                  "currency": "usd",
                  "tax_amount_exclusive": 100,
                  "tax_amount_inclusive": 0,
                  "line_items": {
                    "object": "list",
                    "has_more": false,
                    "data": [
                      { "id": "li_0", "object": "tax.calculation_line_item", "amount": 1000, "amount_tax": 100, "quantity": 1, "reference": "0", "tax_behavior": "exclusive", "tax_code": "txcd_99999999" }
                    ]
                  }
                }
                """));
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig());
        harness.FactoryMock.Verify(f => f.CreateClient("StripeTax"), Times.Never);

        var validation = await harness.Provider.ValidateConfigurationAsync();
        validation.IsValid.ShouldBeTrue();

        var calculation = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            LineItems = [new TaxableLineItem { Sku = "SKU-1", Name = "Item", Amount = 10m, Quantity = 1 }]
        });
        calculation.Success.ShouldBeTrue();

        harness.FactoryMock.Verify(f => f.CreateClient("StripeTax"), Times.Exactly(2));
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WhenReconfiguredAndDisposedConcurrently_CompletesWithoutNullReference()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var harness = CreateHarness(async (_, _, _) =>
        {
            requestStarted.TrySetResult();
            await releaseResponse.Task;
            return JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "id": "taxcalc_concurrent",
                  "object": "tax.calculation",
                  "currency": "usd",
                  "tax_amount_exclusive": 400,
                  "tax_amount_inclusive": 0,
                  "line_items": {
                    "object": "list",
                    "has_more": false,
                    "data": [
                      { "id": "li_0", "object": "tax.calculation_line_item", "amount": 5000, "amount_tax": 400, "quantity": 1, "reference": "0", "tax_behavior": "exclusive", "tax_code": "txcd_99999999" }
                    ]
                  }
                }
                """);
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string>
        {
            ["enableLogging"] = "true"
        }));

        var inFlightTask = harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            LineItems = [new TaxableLineItem { Sku = "SKU-1", Name = "Item", Amount = 50m, Quantity = 1 }]
        });

        await requestStarted.Task;
        await harness.Provider.ConfigureAsync(null);
        harness.Provider.Dispose();
        releaseResponse.SetResult();

        var result = await inFlightTask;
        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(4m);
        result.LineResults.ShouldHaveSingleItem();
        result.LineResults[0].TaxAmount.ShouldBe(4m);
    }

    [Theory]
    [InlineData("USD", "19.99", 1999L, 825L, "8.25")]
    [InlineData("JPY", "1000", 1000L, 100L, "100")]
    [InlineData("KWD", "10.125", 10130L, 510L, "0.51")]
    [InlineData("UGX", "5000", 500000L, 90000L, "900")]
    [InlineData("ISK", "2500", 250000L, 60000L, "600")]
    public async Task CalculateOrderTaxAsync_MultiCurrencyMinorUnits_ConvertsCorrectly(
        string currencyCode,
        string unitAmountText,
        long expectedRequestMinorUnits,
        long mockTaxMinorUnits,
        string expectedTaxText)
    {
        var unitAmount = decimal.Parse(unitAmountText, CultureInfo.InvariantCulture);
        var expectedTaxDecimal = decimal.Parse(expectedTaxText, CultureInfo.InvariantCulture);
        var lowerCurrency = currencyCode.ToLowerInvariant();

        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            $$"""
            {
              "id": "taxcalc_{{lowerCurrency}}",
              "object": "tax.calculation",
              "currency": "{{lowerCurrency}}",
              "tax_amount_exclusive": {{mockTaxMinorUnits}},
              "tax_amount_inclusive": 0,
              "line_items": {
                "object": "list",
                "has_more": false,
                "data": [
                  {
                    "id": "li_0",
                    "object": "tax.calculation_line_item",
                    "amount": {{expectedRequestMinorUnits}},
                    "amount_tax": {{mockTaxMinorUnits}},
                    "quantity": 1,
                    "reference": "0",
                    "tax_behavior": "exclusive",
                    "tax_code": "txcd_99999999"
                  }
                ]
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = currencyCode,
            LineItems =
            [
                new TaxableLineItem { Sku = "MULTI-1", Name = "Item", Amount = unitAmount, Quantity = 1 }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(expectedTaxDecimal);
        result.LineResults.ShouldHaveSingleItem();
        result.LineResults[0].TaxAmount.ShouldBe(expectedTaxDecimal);

        var form = ParseFormBody(harness.Handler.Requests[0].Body);
        form["currency"].ShouldBe(lowerCurrency);
        form["line_items[0][amount]"].ShouldBe(expectedRequestMinorUnits.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WithZeroAmountLineAndPositiveLine_SkipsZeroLineAndPreservesOrder()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "taxcalc_zero_line",
              "object": "tax.calculation",
              "currency": "usd",
              "tax_amount_exclusive": 400,
              "tax_amount_inclusive": 0,
              "line_items": {
                "object": "list",
                "has_more": false,
                "data": [
                  {
                    "id": "li_1",
                    "object": "tax.calculation_line_item",
                    "amount": 5000,
                    "amount_tax": 400,
                    "quantity": 1,
                    "reference": "1",
                    "tax_behavior": "exclusive",
                    "tax_code": "txcd_99999999"
                  }
                ]
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var freeId = Guid.NewGuid();
        var paidId = Guid.NewGuid();
        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            LineItems =
            [
                new TaxableLineItem { LineItemId = freeId, Sku = "FREE-GIFT", Name = "Free Gift", Amount = 0m, Quantity = 1 },
                new TaxableLineItem { LineItemId = paidId, Sku = "PAID-ITEM", Name = "Paid Item", Amount = 50m, Quantity = 1 }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(4m);
        result.LineResults.Count.ShouldBe(2);
        result.LineResults[0].LineItemId.ShouldBe(freeId);
        result.LineResults[0].TaxAmount.ShouldBe(0m);
        result.LineResults[1].LineItemId.ShouldBe(paidId);
        result.LineResults[1].TaxAmount.ShouldBe(4m);

        var form = ParseFormBody(harness.Handler.Requests[0].Body);
        form["line_items[0][reference]"].ShouldBe("1");
        form.ContainsKey("line_items[1][reference]").ShouldBeFalse();
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WhenStripeReturnsApiError_ReturnsFailed()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.BadRequest,
            """
            {
              "error": {
                "code": "customer_tax_location_invalid",
                "message": "The customer's address could not be resolved.",
                "type": "invalid_request_error"
              }
            }
            """)));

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
        result.ErrorMessage.ShouldContain("customer_tax_location_invalid");
        result.ErrorMessage.ShouldContain("address could not be resolved");
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WithMoreThanTenLineItems_PaginatesRemainingLineItems()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/tax/calculations")
            {
                var firstTen = string.Join(",", Enumerable.Range(0, 10).Select(i =>
                    $$"""
                    {
                      "id": "tax_li_{{i}}",
                      "object": "tax.calculation_line_item",
                      "amount": 1000,
                      "amount_tax": 100,
                      "quantity": 1,
                      "reference": "{{i}}",
                      "tax_behavior": "exclusive",
                      "tax_code": "txcd_99999999"
                    }
                    """));

                return Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    $$"""
                    {
                      "id": "taxcalc_paginated",
                      "object": "tax.calculation",
                      "currency": "usd",
                      "tax_amount_exclusive": 1200,
                      "tax_amount_inclusive": 0,
                      "line_items": {
                        "object": "list",
                        "has_more": true,
                        "data": [{{firstTen}}]
                      }
                    }
                    """));
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/tax/calculations/taxcalc_paginated/line_items")
            {
                return Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """
                    {
                      "object": "list",
                      "has_more": false,
                      "data": [
                        {
                          "id": "tax_li_10",
                          "object": "tax.calculation_line_item",
                          "amount": 1000,
                          "amount_tax": 100,
                          "quantity": 1,
                          "reference": "10",
                          "tax_behavior": "exclusive",
                          "tax_code": "txcd_99999999"
                        },
                        {
                          "id": "tax_li_11",
                          "object": "tax.calculation_line_item",
                          "amount": 1000,
                          "amount_tax": 100,
                          "quantity": 1,
                          "reference": "11",
                          "tax_behavior": "exclusive",
                          "tax_code": "txcd_99999999"
                        }
                      ]
                    }
                    """));
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var lineItems = Enumerable.Range(0, 12)
            .Select(i => new TaxableLineItem
            {
                LineItemId = Guid.NewGuid(),
                Sku = $"SKU-{i}",
                Name = $"Item {i}",
                Amount = 10m,
                Quantity = 1
            })
            .ToList();

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            LineItems = lineItems
        });

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(12m);
        result.LineResults.Count.ShouldBe(12);
        result.LineResults.ShouldAllBe(r => r.TaxAmount == 1m && r.TaxRate == 10m);

        harness.Handler.Requests.Count.ShouldBe(2);
        harness.Handler.Requests[1].Method.ShouldBe(HttpMethod.Get);
        harness.Handler.Requests[1].Uri.AbsolutePath.ShouldBe("/v1/tax/calculations/taxcalc_paginated/line_items");
        harness.Handler.Requests[1].Uri.Query.ShouldContain("starting_after=tax_li_9");
        harness.Handler.Requests[1].Uri.Query.ShouldContain("limit=100");
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_InclusiveLineWithoutBreakdown_ComputesEffectiveRateOverNetDenominator()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "taxcalc_inclusive_fallback",
              "object": "tax.calculation",
              "currency": "gbp",
              "tax_amount_exclusive": 0,
              "tax_amount_inclusive": 2000,
              "line_items": {
                "object": "list",
                "has_more": false,
                "data": [
                  {
                    "id": "tax_li_inc",
                    "object": "tax.calculation_line_item",
                    "amount": 12000,
                    "amount_tax": 2000,
                    "quantity": 1,
                    "reference": "0",
                    "tax_behavior": "inclusive",
                    "tax_code": "txcd_99999999"
                  }
                ]
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("GB", null, "SW1A 1AA", "London", "10 Downing St"),
            CurrencyCode = "GBP",
            PricesIncludeTax = true,
            LineItems =
            [
                new TaxableLineItem { Sku = "UK-GROSS", Name = "UK Gross Item", Amount = 120m, Quantity = 1 }
            ]
        });

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(20m);
        result.LineResults.ShouldHaveSingleItem();
        result.LineResults[0].TaxAmount.ShouldBe(20m);
        // 2000 / (12000 - 2000) * 100 = 20%, NOT 2000 / 12000 * 100 = 16.6667%
        result.LineResults[0].TaxRate.ShouldBe(20m);
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_LinesWithAndWithoutTax_SendsTheBehaviorOfEachLineAndAddsUpBothTaxes()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "taxcalc_mixed",
              "object": "tax.calculation",
              "currency": "gbp",
              "tax_amount_exclusive": 2000,
              "tax_amount_inclusive": 500,
              "line_items": {
                "object": "list",
                "has_more": false,
                "data": [
                  { "id": "li_0", "object": "tax.calculation_line_item", "amount": 10000, "amount_tax": 2000, "quantity": 1, "reference": "0", "tax_behavior": "exclusive", "tax_code": "txcd_99999999" },
                  { "id": "li_1", "object": "tax.calculation_line_item", "amount": 10500, "amount_tax": 500, "quantity": 1, "reference": "1", "tax_behavior": "inclusive", "tax_code": "txcd_99999999" }
                ]
              }
            }
            """)));
        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("GB", null, "SW1A 1AA", "London", "10 Downing St"),
            CurrencyCode = "GBP",
            PricesIncludeTax = true,
            LineItems =
            [
                new TaxableLineItem { Sku = "NET", Name = "Net", Amount = 100m, Quantity = 1, PricesIncludeTax = false },
                new TaxableLineItem { Sku = "GROSS", Name = "Gross", Amount = 105m, Quantity = 1 }
            ]
        });

        var form = ParseFormBody(harness.Handler.Requests[0].Body);
        form["line_items[0][tax_behavior]"].ShouldBe("exclusive");
        form["line_items[1][tax_behavior]"].ShouldBe("inclusive");
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.TotalTax.ShouldBe(25m);
        result.LineResults.Select(r => r.TaxAmount).ShouldBe([20m, 5m]);
        result.LineResults.Select(r => r.TaxRate).ShouldBe([20m, 5m]);
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_ForwardsShipFromDetailsAndRecognizedEuVatTaxId()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "taxcalc_b2b",
              "object": "tax.calculation",
              "currency": "eur",
              "tax_amount_exclusive": 0,
              "tax_amount_inclusive": 0,
              "line_items": {
                "object": "list",
                "has_more": false,
                "data": [
                  { "id": "li_0", "object": "tax.calculation_line_item", "amount": 10000, "amount_tax": 0, "quantity": 1, "reference": "0", "tax_behavior": "exclusive", "tax_code": "txcd_99999999" }
                ]
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("DE", null, "10115", "Berlin", "Friedrichstr 1"),
            OriginAddress = CreateAddress("US", "TX", "75001", "Addison", "100 Warehouse Blvd"),
            CurrencyCode = "EUR",
            TaxExemptionNumber = "DE123456789",
            IsEstimate = true,
            LineItems = [new TaxableLineItem { Sku = "B2B-1", Name = "B2B Item", Amount = 100m, Quantity = 1 }]
        });

        result.Success.ShouldBeTrue();
        result.IsEstimated.ShouldBeFalse();

        var form = ParseFormBody(harness.Handler.Requests[0].Body);
        form["ship_from_details[address][country]"].ShouldBe("US");
        form["ship_from_details[address][state]"].ShouldBe("TX");
        form["ship_from_details[address][postal_code]"].ShouldBe("75001");
        form["customer_details[tax_ids][0][type]"].ShouldBe("eu_vat");
        form["customer_details[tax_ids][0][value]"].ShouldBe("DE123456789");
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_OldTransactionDateBeyond31Days_OmitsTaxDateToAvoidStripe400()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "taxcalc_old_edit",
              "object": "tax.calculation",
              "currency": "usd",
              "tax_amount_exclusive": 800,
              "tax_amount_inclusive": 0,
              "line_items": {
                "object": "list",
                "has_more": false,
                "data": [
                  { "id": "li_0", "object": "tax.calculation_line_item", "amount": 10000, "amount_tax": 800, "quantity": 1, "reference": "0", "tax_behavior": "exclusive", "tax_code": "txcd_99999999" }
                ]
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            TransactionDate = DateTime.UtcNow.AddDays(-60),
            LineItems = [new TaxableLineItem { Sku = "OLD-1", Name = "Edited Historical Item", Amount = 100m, Quantity = 1 }]
        });

        result.Success.ShouldBeTrue();
        var form = ParseFormBody(harness.Handler.Requests[0].Body);
        form.ContainsKey("tax_date").ShouldBeFalse();
    }

    [Fact]
    public async Task LifecycleOperations_WhenRecordTransactionsEnabled_CreatesAndReversesTransactions()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/tax/transactions/create_from_calculation")
            {
                return Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """{ "id": "tax_txn_999", "object": "tax.transaction", "reference": "INV-999" }"""));
            }

            if (req.RequestUri!.AbsolutePath == "/v1/tax/transactions/create_reversal")
            {
                return Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """{ "id": "tax_rev_999", "object": "tax.transaction", "reference": "INV-999-refund-1" }"""));
            }

            throw new InvalidOperationException($"Unexpected Stripe request: {req.Method} {req.RequestUri}");
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string>
        {
            ["recordTransactions"] = "true"
        }));

        var commit = await harness.Provider.CommitTransactionAsync(new TaxTransactionCommitRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-999",
            TransactionId = "taxcalc_abc123",
            CurrencyCode = "USD",
            ShippingAddress = CreateAddress("US", "CA")
        });

        commit.Success.ShouldBeTrue();
        commit.Skipped.ShouldBeFalse();
        commit.TransactionId.ShouldBe("tax_txn_999");

        var commitForm = ParseFormBody(harness.Handler.Requests[0].Body);
        commitForm["calculation"].ShouldBe("taxcalc_abc123");
        commitForm["reference"].ShouldBe("INV-999");
        harness.Handler.Requests[0].IdempotencyKey.ShouldNotBeNullOrWhiteSpace();

        var partialRefund = await harness.Provider.RefundTransactionAsync(new TaxTransactionRefundRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-999",
            OriginalTransactionId = "tax_txn_999",
            RefundReference = "INV-999-refund-1",
            CurrencyCode = "USD",
            RefundAmount = 15.50m,
            OriginalInvoiceTotal = 100m,
            IsFullRefund = false
        });

        partialRefund.Success.ShouldBeTrue();
        partialRefund.Skipped.ShouldBeFalse();
        partialRefund.TransactionId.ShouldBe("tax_rev_999");

        var refundForm = ParseFormBody(harness.Handler.Requests[1].Body);
        refundForm["mode"].ShouldBe("partial");
        refundForm["original_transaction"].ShouldBe("tax_txn_999");
        refundForm["flat_amount"].ShouldBe("-1550");
        refundForm["reference"].ShouldBe("INV-999-refund-1");
        harness.Handler.Requests[1].IdempotencyKey.ShouldNotBeNullOrWhiteSpace();
    }

    /// <summary>
    /// Stripe records only its own calculations. With the tax inside the amounts the total is what was paid, and a repeat of
    /// the calculation gives the same one, so nothing is recorded twice.
    /// </summary>
    [Fact]
    public async Task CommitTransactionAsync_TaxCollectedWithoutStripe_CalculatesWithTheTotalThatWasPaid()
    {
        using var harness = CreateHarness((req, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            req.RequestUri!.AbsolutePath == "/v1/tax/calculations"
                ? """
                  { "id": "taxcalc_7001", "object": "tax.calculation", "amount_total": 2750, "currency": "usd", "tax_amount_exclusive": 0, "tax_amount_inclusive": 220,
                    "shipping_cost": { "amount": 550, "amount_tax": 44, "tax_behavior": "inclusive", "tax_code": "txcd_92010001" },
                    "line_items": { "object": "list", "has_more": false, "data": [
                      { "id": "tax_li_1", "object": "tax.calculation_line_item", "amount": 2200, "amount_tax": 176, "quantity": 2, "reference": "0", "tax_behavior": "inclusive", "tax_code": "txcd_99999999" } ] } }
                  """
                : """{ "id": "tax_txn_7001", "object": "tax.transaction", "reference": "INV-7001" }""")));
        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string> { ["recordTransactions"] = "true" }));

        var result = await harness.Provider.CommitTransactionAsync(CreateCollectedSale());
        await harness.Provider.CommitTransactionAsync(CreateCollectedSale());

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.TransactionId.ShouldBe("tax_txn_7001");
        result.ProviderTax.ShouldBe(2.2m);
        var requests = harness.Handler.Requests;
        requests.Select(r => r.Uri.AbsolutePath).ShouldBe(
        [
            "/v1/tax/calculations", "/v1/tax/transactions/create_from_calculation",
            "/v1/tax/calculations", "/v1/tax/transactions/create_from_calculation"
        ]);
        requests[0].IdempotencyKey.ShouldNotBeNullOrWhiteSpace();
        requests[2].IdempotencyKey.ShouldBe(requests[0].IdempotencyKey);
        requests[3].IdempotencyKey.ShouldBe(requests[1].IdempotencyKey);
        var calculation = ParseFormBody(requests[0].Body);
        calculation["line_items[0][amount]"].ShouldBe("2200");
        calculation["line_items[0][tax_behavior]"].ShouldBe("inclusive");
        calculation["shipping_cost[amount]"].ShouldBe("550");
        calculation["shipping_cost[tax_behavior]"].ShouldBe("inclusive");
        ParseFormBody(requests[1].Body)["calculation"].ShouldBe("taxcalc_7001");
    }

    [Fact]
    public async Task CommitTransactionAsync_TaxCollectedWithoutStripe_CalculationFails_NothingIsRecorded()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.BadRequest,
            """{ "error": { "type": "invalid_request_error", "message": "Address not valid." } }""")));
        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string> { ["recordTransactions"] = "true" }));

        var result = await harness.Provider.CommitTransactionAsync(CreateCollectedSale());

        (result.Success, result.IsRefused).ShouldBe((false, true));
        harness.Handler.Requests.ShouldHaveSingleItem();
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
    public async Task VoidTransactionAsync_WhenEnabled_ReversesFullTransactionWithIdempotencyKeyAndSkipsCalculations()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            req.RequestUri!.AbsolutePath.ShouldBe("/v1/tax/transactions/create_reversal");
            return Task.FromResult(JsonResponse(
                HttpStatusCode.OK,
                """{ "id": "tax_rev_void_1", "object": "tax.transaction", "reference": "INV-VOID-1-void" }"""));
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string>
        {
            ["recordTransactions"] = "true"
        }));

        var invoiceId = Guid.NewGuid();
        var skipped = await harness.Provider.VoidTransactionAsync(new TaxTransactionVoidRequest
        {
            InvoiceId = invoiceId,
            InvoiceNumber = "INV-VOID-1",
            TransactionId = "taxcalc_unrecorded"
        });
        skipped.Success.ShouldBeTrue();
        skipped.Skipped.ShouldBeTrue();
        harness.Handler.Requests.ShouldBeEmpty();

        var voided = await harness.Provider.VoidTransactionAsync(new TaxTransactionVoidRequest
        {
            InvoiceId = invoiceId,
            InvoiceNumber = "INV-VOID-1",
            TransactionId = "tax_txn_void_1",
            Reason = "Customer cancelled"
        });

        voided.Success.ShouldBeTrue();
        voided.Skipped.ShouldBeFalse();
        voided.TransactionId.ShouldBe("tax_rev_void_1");
        harness.Handler.Requests.ShouldHaveSingleItem();
        harness.Handler.Requests[0].IdempotencyKey.ShouldBe($"merchello-tax-void-{invoiceId:N}-tax_txn_void_1");
        var voidForm = ParseFormBody(harness.Handler.Requests[0].Body);
        voidForm["mode"].ShouldBe("full");
        voidForm["original_transaction"].ShouldBe("tax_txn_void_1");
        voidForm["reference"].ShouldBe("INV-VOID-1-void");
    }

    [Fact]
    public async Task RefundTransactionAsync_WithProviderCoveredTotal_PromotesToFullOrCapsWhenPriorRefundsExist()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """{ "id": "tax_rev_capped", "object": "tax.transaction" }""")));

        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string>
        {
            ["recordTransactions"] = "true"
        }));

        // First refund exceeds ProviderCoveredTotal ($110) on $170 invoice (which includes $60 gift card/fee) -> promote to mode=full
        var fullPromotion = await harness.Provider.RefundTransactionAsync(new TaxTransactionRefundRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-CAP-1",
            OriginalTransactionId = "tax_txn_cap_1",
            RefundReference = "INV-CAP-1-ref-1",
            CurrencyCode = "USD",
            RefundAmount = 120m,
            OriginalInvoiceTotal = 170m,
            ProviderCoveredTotal = 110m,
            HasPriorRefunds = false,
            IsFullRefund = false
        });

        fullPromotion.Success.ShouldBeTrue();
        var form1 = ParseFormBody(harness.Handler.Requests[0].Body);
        form1["mode"].ShouldBe("full");
        form1.ContainsKey("flat_amount").ShouldBeFalse();

        // When prior refunds already exist, never send mode=full; cap flat_amount to ProviderCoveredTotal
        var cappedPartial = await harness.Provider.RefundTransactionAsync(new TaxTransactionRefundRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-CAP-2",
            OriginalTransactionId = "tax_txn_cap_2",
            RefundReference = "INV-CAP-2-ref-2",
            CurrencyCode = "USD",
            RefundAmount = 120m,
            OriginalInvoiceTotal = 170m,
            ProviderCoveredTotal = 110m,
            HasPriorRefunds = true,
            IsFullRefund = false
        });

        cappedPartial.Success.ShouldBeTrue();
        var form2 = ParseFormBody(harness.Handler.Requests[1].Body);
        form2["mode"].ShouldBe("partial");
        form2["flat_amount"].ShouldBe("-11000");
    }

    [Theory]
    [InlineData("DE-123456", "US")]
    [InlineData("DE-123456789", "US")]
    [InlineData("MT-123456", "US")]
    [InlineData("CA-123456789", "US")]
    [InlineData("NO-123456", "US")]
    [InlineData("DE-123456", "DE")]
    [InlineData("CH-123456", "CH")]
    [InlineData("NO-123456", "NO")]
    [InlineData("GB12345", "GB")]
    [InlineData("SG12345678", "SG")]
    [InlineData("CA123456789012345", "CA")]
    public void TryResolveStripeTaxId_UsPermitsAndInvalidFormats_ReturnNull(string rawTaxId, string destinationCountry)
    {
        var resolved = StripeTaxProvider.TryResolveStripeTaxId(rawTaxId, destinationCountry);
        resolved.ShouldBeNull();
    }

    [Theory]
    [InlineData("GR123456789", "GR", "eu_vat", "EL123456789")]
    [InlineData("EL123456789", "GR", "eu_vat", "EL123456789")]
    [InlineData("DE123456789", "DE", "eu_vat", "DE123456789")]
    [InlineData("NL123456789B01", "NL", "eu_vat", "NL123456789B01")]
    [InlineData("CHE123456789mwst", "CH", "ch_vat", "CHE-123.456.789 MWST")]
    [InlineData("CHE-123.456.789 TVA", "CH", "ch_vat", "CHE-123.456.789 TVA")]
    [InlineData("NO123456789MVA", "NO", "no_vat", "123456789MVA")]
    [InlineData("123456789MVA", "NO", "no_vat", "123456789MVA")]
    [InlineData("GB123456789", "GB", "gb_vat", "GB123456789")]
    [InlineData("GBGD001", "GB", "gb_vat", "GBGD001")]
    [InlineData("CA123456789RT0001", "CA", "ca_bn", "123456789")]
    [InlineData("SGM12345678X", "SG", "sg_gst", "M12345678X")]
    [InlineData("ZA4123456789", "ZA", "za_vat", "4123456789")]
    public void TryResolveStripeTaxId_ValidInternationalFormats_NormalizesAndMapsCorrectly(
        string rawTaxId,
        string destinationCountry,
        string expectedType,
        string expectedValue)
    {
        var resolved = StripeTaxProvider.TryResolveStripeTaxId(rawTaxId, destinationCountry);
        resolved.ShouldNotBeNull();
        resolved!.Type.ShouldBe(expectedType);
        resolved.Value.ShouldBe(expectedValue);
    }

    /// <summary>After a refusal nothing is recorded. After a server error or a time-out nobody knows.</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.RequestTimeout, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public async Task LifecycleOperations_OnlyAClientErrorIsARefusal(HttpStatusCode status, bool isRefused)
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(status, """{ "error": { "type": "invalid_request_error", "message": "No." } }""")));
        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string> { ["recordTransactions"] = "true" }));

        TaxTransactionLifecycleResult[] results =
        [
            await harness.Provider.CommitTransactionAsync(new TaxTransactionCommitRequest
            {
                InvoiceId = Guid.NewGuid(),
                InvoiceNumber = "INV-9",
                TransactionId = "taxcalc_9",
                CurrencyCode = "USD",
                ShippingAddress = CreateAddress("US", "CA")
            }),
            await harness.Provider.VoidTransactionAsync(new TaxTransactionVoidRequest
            {
                InvoiceId = Guid.NewGuid(),
                InvoiceNumber = "INV-9",
                TransactionId = "tax_9"
            }),
            await harness.Provider.RefundTransactionAsync(new TaxTransactionRefundRequest
            {
                InvoiceId = Guid.NewGuid(),
                InvoiceNumber = "INV-9",
                OriginalTransactionId = "tax_9",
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
    public async Task LifecycleOperations_WhenRecordTransactionsDisabled_ReturnsSkippedWithoutHttpCall()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var commit = await harness.Provider.CommitTransactionAsync(new TaxTransactionCommitRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-1",
            TransactionId = "taxcalc_1",
            CurrencyCode = "USD",
            ShippingAddress = CreateAddress("US", "CA")
        });

        commit.Success.ShouldBeTrue();
        commit.Skipped.ShouldBeTrue();
        harness.Handler.Requests.ShouldBeEmpty();
    }

    #endregion

    #region Shipping Tax Configuration

    [Fact]
    public async Task GetShippingTaxConfigurationAsync_ReturnsProviderCalculated()
    {
        using var provider = new StripeTaxProvider(CreateCurrencyService());

        var result = await provider.GetShippingTaxConfigurationAsync("US", "CA");

        result.Mode.ShouldBe(ShippingTaxMode.ProviderCalculated);
        result.Rate.ShouldBeNull();
    }

    #endregion

    private sealed class ProviderHarness(
        StripeTaxProvider provider,
        StubHttpMessageHandler handler,
        HttpClient httpClient,
        Mock<IHttpClientFactory> factoryMock) : IDisposable
    {
        public StripeTaxProvider Provider { get; } = provider;
        public StubHttpMessageHandler Handler { get; } = handler;
        public Mock<IHttpClientFactory> FactoryMock { get; } = factoryMock;

        public void Dispose()
        {
            Provider.Dispose();
            httpClient.Dispose();
            Handler.Dispose();
        }
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri Uri,
        string? AuthorizationHeader,
        string? IdempotencyKey,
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

            var idempotencyKey = request.Headers.TryGetValues("Idempotency-Key", out var values)
                ? values.FirstOrDefault()
                : null;

            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri!,
                request.Headers.Authorization?.ToString(),
                idempotencyKey,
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
