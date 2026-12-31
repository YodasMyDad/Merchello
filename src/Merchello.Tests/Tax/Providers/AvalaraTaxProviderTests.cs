using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Tax.Providers.BuiltIn;
using Merchello.Core.Tax.Providers.Models;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Tax.Providers;

/// <summary>
/// Unit and mocked HTTP protocol tests for <see cref="AvalaraTaxProvider"/>.
/// </summary>
public class AvalaraTaxProviderTests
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

    private static ProviderHarness CreateHarness(
        Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>>? responder = null)
    {
        var handler = new StubHttpMessageHandler(responder);
        var httpClient = new HttpClient(handler);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("Avalara")).Returns(httpClient);

        var provider = new AvalaraTaxProvider(logger: null, httpClientFactory: factoryMock.Object);
        return new ProviderHarness(provider, handler, httpClient, factoryMock);
    }

    private static TaxProviderConfiguration CreateValidConfig(
        string accountId = "2000000000",
        string licenseKey = "license-key-secret",
        string companyCode = "DEFAULT",
        string environment = "sandbox",
        Dictionary<string, string>? overrides = null)
    {
        var values = new Dictionary<string, string>
        {
            ["accountId"] = accountId,
            ["licenseKey"] = licenseKey,
            ["companyCode"] = companyCode,
            ["environment"] = environment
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

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json)
        => new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    #region Metadata & Configuration Fields

    [Fact]
    public void Metadata_HasExpectedValues()
    {
        using var provider = new AvalaraTaxProvider();

        provider.Metadata.Alias.ShouldBe("avalara");
        provider.Metadata.DisplayName.ShouldBe("Avalara AvaTax");
        provider.Metadata.RequiresApiCredentials.ShouldBeTrue();
        provider.Metadata.SupportsRealTimeCalculation.ShouldBeTrue();
        provider.Metadata.Icon.ShouldBe("icon-cloud");
        provider.Metadata.IconSvg.ShouldBe(ProviderBrandLogoCatalog.Avalara);
        provider.Metadata.Description.ShouldNotBeNullOrWhiteSpace();
        provider.Metadata.Description.ShouldContain("Avalara");
        provider.Metadata.SetupInstructions.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task GetConfigurationFieldsAsync_ReturnsExpectedModalSupportedFields()
    {
        using var provider = new AvalaraTaxProvider();

        var fields = (await provider.GetConfigurationFieldsAsync()).ToList();

        fields.Count.ShouldBe(8);
        fields.ShouldAllBe(f => ModalSupportedFieldTypes.Contains(f.FieldType));

        var accountIdField = fields.Single(f => f.Key == "accountId");
        accountIdField.Label.ShouldBe("Account ID");
        accountIdField.FieldType.ShouldBe(ConfigurationFieldType.Text);
        accountIdField.IsRequired.ShouldBeTrue();
        accountIdField.IsSensitive.ShouldBeFalse();

        var licenseKeyField = fields.Single(f => f.Key == "licenseKey");
        licenseKeyField.Label.ShouldBe("License Key");
        licenseKeyField.FieldType.ShouldBe(ConfigurationFieldType.Password);
        licenseKeyField.IsRequired.ShouldBeTrue();
        licenseKeyField.IsSensitive.ShouldBeTrue();

        var companyCodeField = fields.Single(f => f.Key == "companyCode");
        companyCodeField.Label.ShouldBe("Company Code");
        companyCodeField.FieldType.ShouldBe(ConfigurationFieldType.Text);
        companyCodeField.IsRequired.ShouldBeTrue();
        companyCodeField.DefaultValue.ShouldBe("DEFAULT");

        var environmentField = fields.Single(f => f.Key == "environment");
        environmentField.Label.ShouldBe("Environment");
        environmentField.FieldType.ShouldBe(ConfigurationFieldType.Select);
        environmentField.IsRequired.ShouldBeTrue();
        environmentField.DefaultValue.ShouldBe("sandbox");
        environmentField.Options.ShouldNotBeNull();
        environmentField.Options.Count().ShouldBe(2);

        var loggingField = fields.Single(f => f.Key == "enableLogging");
        loggingField.FieldType.ShouldBe(ConfigurationFieldType.Checkbox);
        loggingField.IsRequired.ShouldBeFalse();
        loggingField.DefaultValue.ShouldBe("false");

        var mappingField = fields.Single(f => f.Key == "taxGroupMappings");
        mappingField.Label.ShouldBe("Tax Group Mappings");
        mappingField.FieldType.ShouldBe(ConfigurationFieldType.TaxGroupMapping);
        mappingField.IsRequired.ShouldBeFalse();

        var shippingField = fields.Single(f => f.Key == "shippingTaxCode");
        shippingField.Label.ShouldBe("Shipping Tax Code");
        shippingField.FieldType.ShouldBe(ConfigurationFieldType.Text);
        shippingField.DefaultValue.ShouldBe("FR020100");

        var commitField = fields.Single(f => f.Key == "commitTransactions");
        commitField.FieldType.ShouldBe(ConfigurationFieldType.Checkbox);
        commitField.IsRequired.ShouldBeFalse();
        commitField.DefaultValue.ShouldBe("false");
    }

    #endregion

    #region Configuration & Validation

    [Fact]
    public async Task CalculateOrderTaxAsync_WhenNotConfigured_ReturnsFailed()
    {
        using var provider = new AvalaraTaxProvider();
        var request = CreateTaxRequest("US", "CA");

        var result = await provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
        result.ErrorMessage.ShouldContain("not configured");
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WhenTaxExempt_ReturnsZeroTaxWithoutHttpCall()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            IsTaxExempt = true,
            LineItems =
            [
                new TaxableLineItem { Sku = "TEST-001", Name = "Test Product", Amount = 100m, Quantity = 1 }
            ]
        };

        var result = await harness.Provider.CalculateOrderTaxAsync(request);

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(0m);
        result.LineResults.ShouldHaveSingleItem();
        result.LineResults[0].TaxAmount.ShouldBe(0m);
        result.LineResults[0].IsTaxable.ShouldBeTrue();
        harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WithoutCountryCode_WhenConfigured_ReturnsFailedWithoutHttpCall()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var missingCountryAddress = CreateAddress(string.Empty, null);
        missingCountryAddress.CountryCode = null;
        missingCountryAddress.TownCity = "Los Angeles";

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = missingCountryAddress,
            CurrencyCode = "USD",
            LineItems = [new TaxableLineItem { Sku = "TEST-001", Name = "Test Product", Amount = 100m, Quantity = 1 }]
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("country code");
        harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ValidateConfigurationAsync_WhenNotConfigured_ReturnsInvalid()
    {
        using var provider = new AvalaraTaxProvider();

        var result = await provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task ConfigureAsync_WithNullConfiguration_ClearsConfig()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateValidConfig());
        await harness.Provider.ConfigureAsync(null);

        var result = await harness.Provider.CalculateOrderTaxAsync(CreateTaxRequest("US", "CA"));

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("not configured");
    }

    [Fact]
    public async Task ConfigureAsync_WithNonNumericAccountId_RecordsValidationErrorWithoutThrowing()
    {
        using var provider = new AvalaraTaxProvider();
        await provider.ConfigureAsync(CreateValidConfig(accountId: "acct-id"));

        var validation = await provider.ValidateConfigurationAsync();
        validation.IsValid.ShouldBeFalse();
        validation.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task ValidateConfigurationAsync_ValidCredentialsAndActiveCompany_ReturnsValidWithDetails()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/utilities/ping", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """{ "version": "26.11.1", "authenticated": true, "authenticationType": "AccountIdLicenseKey" }"""));
            }

            if (req.RequestUri!.AbsolutePath.EndsWith("/companies", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """
                    {
                      "@recordsetCount": 1,
                      "value": [
                        {
                          "id": 42,
                          "companyCode": "ACME",
                          "name": "Acme Corp",
                          "isActive": true,
                          "isTest": false,
                          "defaultCountry": "US"
                        }
                      ]
                    }
                    """));
            }

            throw new InvalidOperationException($"Unexpected Avalara request: {req.Method} {req.RequestUri}");
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig(companyCode: "ACME", environment: "sandbox"));

        var result = await harness.Provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeTrue();
        result.Details.ShouldNotBeNull();
        result.Details!["version"].ShouldBe("26.11.1");
        result.Details["authenticated"].ShouldBe("true");
        result.Details["environment"].ShouldBe("Sandbox");
        result.Details["companyCode"].ShouldBe("ACME");
        result.Details["companyName"].ShouldBe("Acme Corp");
        result.Details["defaultCountry"].ShouldBe("US");
        result.Details["commitTransactions"].ShouldBe("Disabled");

        harness.Handler.Requests.Count.ShouldBe(2);
        harness.Handler.Requests[0].Uri.Host.ShouldBe("sandbox-rest.avatax.com");
        harness.Handler.Requests[0].Uri.AbsolutePath.ShouldBe("/api/v2/utilities/ping");
        harness.Handler.Requests[1].Uri.AbsolutePath.ShouldBe("/api/v2/companies");
        Uri.UnescapeDataString(harness.Handler.Requests[1].Uri.Query).ShouldContain("companyCode eq 'ACME'");
    }

    [Fact]
    public async Task ValidateConfigurationAsync_MissingCompanyCode_ReturnsInvalid()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/utilities/ping", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{ "version": "26.11.1", "authenticated": true }"""));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{ "@recordsetCount": 0, "value": [] }"""));
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig(companyCode: "NONEXISTENT"));

        var result = await harness.Provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("NONEXISTENT");
        result.ErrorMessage.ShouldContain("not found");
    }

    [Fact]
    public async Task ValidateConfigurationAsync_InactiveCompany_ReturnsInvalid()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/utilities/ping", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{ "version": "26.11.1", "authenticated": true }"""));
            }

            return Task.FromResult(JsonResponse(
                HttpStatusCode.OK,
                """{ "@recordsetCount": 1, "value": [{ "id": 7, "companyCode": "ARCHIVED", "name": "Old Co", "isActive": false }] }"""));
        });

        await harness.Provider.ConfigureAsync(CreateValidConfig(companyCode: "ARCHIVED"));

        var result = await harness.Provider.ValidateConfigurationAsync();

        result.IsValid.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("inactive");
    }

    #endregion

    #region CalculateOrderTaxAsync Protocol & Mapping Tests

    [Fact]
    public async Task CalculateOrderTaxAsync_Estimate_SendsSalesOrderWithShipFromAndMapsExactDetailRates()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": 1001,
              "code": "SO-1001",
              "status": "Temporary",
              "type": "SalesOrder",
              "totalTax": 9.08,
              "lines": [
                {
                  "lineNumber": "1",
                  "itemCode": "WIDGET-1",
                  "taxCode": "P0000000",
                  "taxableAmount": 100.00,
                  "tax": 8.25,
                  "details": [
                    { "country": "US", "region": "CA", "rate": 0.06, "tax": 6.00 },
                    { "country": "US", "region": "CA", "rate": 0.0225, "tax": 2.25 }
                  ]
                },
                {
                  "lineNumber": "SHIPPING",
                  "itemCode": "SHIPPING",
                  "taxCode": "FR020100",
                  "taxableAmount": 10.00,
                  "tax": 0.83
                }
              ]
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var lineItemId = Guid.NewGuid();
        var request = new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA", "90001", "Los Angeles", "123 Main St"),
            OriginAddress = CreateAddress("US", "WA", "98101", "Seattle", "500 Warehouse Way"),
            CurrencyCode = "USD",
            ShippingAmount = 10m,
            CustomerEmail = "buyer@example.com",
            IsEstimate = true,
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
        result.TransactionId.ShouldBe("SO-1001");
        result.TotalTax.ShouldBe(9.08m);
        result.ShippingTax.ShouldBe(0.83m);
        result.LineResults.ShouldHaveSingleItem();
        result.LineResults[0].LineItemId.ShouldBe(lineItemId);
        result.LineResults[0].TaxAmount.ShouldBe(8.25m);
        result.LineResults[0].TaxRate.ShouldBe(8.25m);
        result.LineResults[0].TaxJurisdiction.ShouldBe("US-CA");
        result.LineResults[0].ExtendedData.ShouldNotBeNull();
        result.LineResults[0].ExtendedData!["taxCode"].ShouldBe("P0000000");

        harness.Handler.Requests.ShouldHaveSingleItem();
        var captured = harness.Handler.Requests[0];
        captured.Method.ShouldBe(HttpMethod.Post);
        captured.Uri.AbsolutePath.ShouldBe("/api/v2/transactions/create");

        using var doc = JsonDocument.Parse(captured.Body!);
        var root = doc.RootElement;
        root.GetProperty("type").GetString().ShouldBe("SalesOrder");
        root.GetProperty("companyCode").GetString().ShouldBe("DEFAULT");
        root.GetProperty("email").GetString().ShouldBe("buyer@example.com");
        root.GetProperty("addresses").GetProperty("shipTo").GetProperty("region").GetString().ShouldBe("CA");
        root.GetProperty("addresses").GetProperty("shipFrom").GetProperty("region").GetString().ShouldBe("WA");
        root.GetProperty("addresses").GetProperty("shipFrom").GetProperty("postalCode").GetString().ShouldBe("98101");
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_AuthoritativeWithReference_UsesCreateOrAdjustWithOtherReasonAndAcceptsAdjustedStatus()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": 2002,
              "code": "INV-2026-0042",
              "status": "Adjusted",
              "type": "SalesInvoice",
              "totalTax": 16.50,
              "lines": [
                {
                  "lineNumber": "1",
                  "itemCode": "BOOK-1",
                  "taxCode": "PB100000",
                  "taxableAmount": 200.00,
                  "tax": 16.50,
                  "details": [
                    { "country": "US", "region": "CA", "rate": 0.0825, "tax": 16.50 }
                  ]
                }
              ]
            }
            """)));

        var booksGroupId = Guid.NewGuid();
        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string>
        {
            ["taxGroupMappings"] = $"{{\"{booksGroupId}\":\"PB100000\"}}"
        }));

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            ReferenceNumber = "INV-2026-0042",
            IsEstimate = false,
            PricesIncludeTax = true,
            LineItems =
            [
                new TaxableLineItem { Sku = "BOOK-1", Name = "Hardcover", Amount = 100m, Quantity = 2, TaxGroupId = booksGroupId }
            ]
        });

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(16.50m);
        result.TransactionId.ShouldBe("INV-2026-0042");

        harness.Handler.Requests.ShouldHaveSingleItem();
        var captured = harness.Handler.Requests[0];
        captured.Uri.AbsolutePath.ShouldBe("/api/v2/transactions/createoradjust");

        using var doc = JsonDocument.Parse(captured.Body!);
        var root = doc.RootElement;
        root.GetProperty("adjustmentReason").GetString().ShouldBe("Other");
        root.GetProperty("adjustmentDescription").GetString().ShouldNotBeNullOrWhiteSpace();

        var inner = root.GetProperty("createTransactionModel");
        inner.GetProperty("type").GetString().ShouldBe("SalesInvoice");
        inner.GetProperty("code").GetString().ShouldBe("INV-2026-0042");
        inner.GetProperty("lines")[0].GetProperty("taxCode").GetString().ShouldBe("PB100000");
        inner.GetProperty("lines")[0].GetProperty("taxIncluded").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_LinesWithAndWithoutTax_SendsTaxIncludedPerLine()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": 2003,
              "code": "MIXED",
              "status": "Temporary",
              "type": "SalesOrder",
              "totalTax": 25.00,
              "lines": [
                { "lineNumber": "1", "itemCode": "NET", "taxableAmount": 100.00, "tax": 20.00, "details": [ { "country": "GB", "rate": 0.20, "tax": 20.00 } ] },
                { "lineNumber": "2", "itemCode": "GROSS", "taxableAmount": 100.00, "tax": 5.00, "details": [ { "country": "GB", "rate": 0.05, "tax": 5.00 } ] }
              ]
            }
            """)));
        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "GBP",
            IsEstimate = true,
            PricesIncludeTax = true,
            LineItems =
            [
                new TaxableLineItem { Sku = "NET", Name = "Net", Amount = 100m, Quantity = 1, PricesIncludeTax = false },
                new TaxableLineItem { Sku = "GROSS", Name = "Gross", Amount = 105m, Quantity = 1 }
            ]
        });

        using var doc = JsonDocument.Parse(harness.Handler.Requests[0].Body!);
        doc.RootElement.GetProperty("lines").EnumerateArray()
            .Select(l => (l.GetProperty("amount").GetDecimal(), l.GetProperty("taxIncluded").GetBoolean()))
            .ShouldBe([(100m, false), (105m, true)]);
        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.TotalTax.ShouldBe(25m);
        result.LineResults.Select(r => r.TaxAmount).ShouldBe([20m, 5m]);
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_TaxExemptInternationalVatId_SetsBothBusinessIdentificationNoAndExemptionNo()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": 3003,
              "code": "INV-EU-1",
              "status": "Saved",
              "type": "SalesInvoice",
              "totalTax": 0.00,
              "lines": [
                { "lineNumber": "1", "itemCode": "SAAS-1", "taxCode": "P0000000", "taxableAmount": 100.00, "tax": 0.00 }
              ]
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("DE", null, "10115", "Berlin", "Friedrichstr 1"),
            CurrencyCode = "EUR",
            ReferenceNumber = "INV-EU-1",
            IsEstimate = false,
            IsTaxExempt = true,
            TaxExemptionNumber = "DE123456789",
            LineItems = [new TaxableLineItem { Sku = "SAAS-1", Name = "B2B License", Amount = 100m, Quantity = 1 }]
        });

        result.Success.ShouldBeTrue();

        using var doc = JsonDocument.Parse(harness.Handler.Requests[0].Body!);
        var inner = doc.RootElement.GetProperty("createTransactionModel");
        inner.GetProperty("businessIdentificationNo").GetString().ShouldBe("DE123456789");
        inner.GetProperty("exemptionNo").GetString().ShouldBe("DE123456789");
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_NonExemptInternationalVatId_SetsOnlyBusinessIdentificationNo()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": 30031,
              "code": "INV-EU-2",
              "status": "Saved",
              "type": "SalesInvoice",
              "totalTax": 0.00,
              "lines": [
                { "lineNumber": "1", "itemCode": "SAAS-1", "taxCode": "P0000000", "taxableAmount": 100.00, "tax": 0.00 }
              ]
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("DE", null, "10115", "Berlin", "Friedrichstr 1"),
            CurrencyCode = "EUR",
            ReferenceNumber = "INV-EU-2",
            IsEstimate = false,
            IsTaxExempt = false,
            TaxExemptionNumber = "DE123456789",
            LineItems = [new TaxableLineItem { Sku = "SAAS-1", Name = "B2B License", Amount = 100m, Quantity = 1 }]
        });

        result.Success.ShouldBeTrue();

        using var doc = JsonDocument.Parse(harness.Handler.Requests[0].Body!);
        var inner = doc.RootElement.GetProperty("createTransactionModel");
        inner.GetProperty("businessIdentificationNo").GetString().ShouldBe("DE123456789");
        inner.TryGetProperty("exemptionNo", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_UsExemptionNumber_SetsExemptionNo()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": 3004,
              "code": "INV-US-1",
              "status": "Saved",
              "type": "SalesInvoice",
              "totalTax": 0.00,
              "lines": [
                { "lineNumber": "1", "itemCode": "WHOLESALE-1", "taxCode": "P0000000", "taxableAmount": 100.00, "tax": 0.00 }
              ]
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            ReferenceNumber = "INV-US-1",
            IsEstimate = false,
            IsTaxExempt = true,
            TaxExemptionNumber = "CA-RESALE-998877",
            LineItems = [new TaxableLineItem { Sku = "WHOLESALE-1", Name = "Bulk", Amount = 100m, Quantity = 1 }]
        });

        result.Success.ShouldBeTrue();

        using var doc = JsonDocument.Parse(harness.Handler.Requests[0].Body!);
        var inner = doc.RootElement.GetProperty("createTransactionModel");
        inner.GetProperty("exemptionNo").GetString().ShouldBe("CA-RESALE-998877");
        inner.TryGetProperty("businessIdentificationNo", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_LongIdentifiers_TruncatesToAvalaraFieldLimits()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": 3005,
              "code": "LONG",
              "status": "Saved",
              "type": "SalesInvoice",
              "totalTax": 5.00,
              "lines": [
                { "lineNumber": "1", "itemCode": "SKU", "taxableAmount": 100.00, "tax": 5.00 }
              ]
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var longRef = "INV-" + new string('A', 75);
        var longEmail = new string('e', 60) + "@example.com";
        var longSku = "SKU-" + new string('X', 75);

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            ReferenceNumber = longRef,
            CustomerEmail = longEmail,
            IsEstimate = false,
            LineItems = [new TaxableLineItem { Sku = longSku, Name = "Long Item", Amount = 100m, Quantity = 1 }]
        });

        result.Success.ShouldBeTrue();

        using var doc = JsonDocument.Parse(harness.Handler.Requests[0].Body!);
        var inner = doc.RootElement.GetProperty("createTransactionModel");
        inner.GetProperty("code").GetString()!.Length.ShouldBeLessThanOrEqualTo(50);
        inner.GetProperty("customerCode").GetString()!.Length.ShouldBeLessThanOrEqualTo(50);
        inner.GetProperty("email").GetString()!.Length.ShouldBeLessThanOrEqualTo(50);
        inner.GetProperty("lines")[0].GetProperty("itemCode").GetString()!.Length.ShouldBeLessThanOrEqualTo(50);

        // Deterministic hash preserves distinct codes for long references with the same prefix.
        var codeA = AvalaraTaxProvider.FormatDocumentCode(longRef + "-1");
        var codeB = AvalaraTaxProvider.FormatDocumentCode(longRef + "-2");
        codeA.ShouldNotBe(codeB);
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_EmptyLinesAndZeroShipping_ShortCircuitsWithoutHttpCall()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var result = await harness.Provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress("US", "CA"),
            CurrencyCode = "USD",
            ShippingAmount = 0m,
            LineItems = []
        });

        result.Success.ShouldBeTrue();
        result.TotalTax.ShouldBe(0m);
        result.LineResults.ShouldBeEmpty();
        harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task CalculateOrderTaxAsync_WhenAvalaraReturnsApiError_ReturnsFailedWithCodeAndMessage()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.BadRequest,
            """
            {
              "error": {
                "code": "InvalidAddress",
                "message": "The address value was incomplete.",
                "target": "IncorrectData"
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateValidConfig());

        var result = await harness.Provider.CalculateOrderTaxAsync(CreateTaxRequest("US", "CA"));

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("InvalidAddress");
        result.ErrorMessage.ShouldContain("incomplete");
    }

    #endregion

    #region Transaction Lifecycle (Commit / Void / Refund)

    [Fact]
    public async Task LifecycleOperations_WhenCommitTransactionsDisabled_ReturnSkippedWithoutHttpCalls()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateValidConfig(overrides: new Dictionary<string, string>
        {
            ["commitTransactions"] = "false"
        }));

        var commit = await harness.Provider.CommitTransactionAsync(new TaxTransactionCommitRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-100",
            TransactionId = "INV-100",
            CurrencyCode = "USD",
            ShippingAddress = CreateAddress("US", "CA")
        });
        var voided = await harness.Provider.VoidTransactionAsync(new TaxTransactionVoidRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-100",
            TransactionId = "INV-100"
        });
        var refunded = await harness.Provider.RefundTransactionAsync(new TaxTransactionRefundRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-100",
            OriginalTransactionId = "INV-100",
            RefundReference = "INV-100-ref-1",
            CurrencyCode = "USD",
            RefundAmount = 50m,
            OriginalInvoiceTotal = 100m
        });

        commit.Success.ShouldBeTrue();
        commit.Skipped.ShouldBeTrue();
        voided.Success.ShouldBeTrue();
        voided.Skipped.ShouldBeTrue();
        refunded.Success.ShouldBeTrue();
        refunded.Skipped.ShouldBeTrue();
        harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task CommitTransactionAsync_WhenEnabled_CommitsSalesInvoice()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """{ "id": 5001, "code": "INV-5001", "status": "Committed" }""")));

        await harness.Provider.ConfigureAsync(CreateValidConfig(
            companyCode: "ACME",
            overrides: new Dictionary<string, string> { ["commitTransactions"] = "true" }));

        var result = await harness.Provider.CommitTransactionAsync(new TaxTransactionCommitRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-5001",
            TransactionId = "INV-5001",
            CurrencyCode = "USD",
            ShippingAddress = CreateAddress("US", "CA")
        });

        result.Success.ShouldBeTrue();
        result.Skipped.ShouldBeFalse();
        result.TransactionId.ShouldBe("INV-5001");

        harness.Handler.Requests.ShouldHaveSingleItem();
        harness.Handler.Requests[0].Method.ShouldBe(HttpMethod.Post);
        harness.Handler.Requests[0].Uri.AbsolutePath.ShouldBe("/api/v2/companies/ACME/transactions/INV-5001/commit");
        using var doc = JsonDocument.Parse(harness.Handler.Requests[0].Body!);
        doc.RootElement.GetProperty("commit").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task CommitTransactionAsync_WhenTransactionIdNullOrWhitespace_ReturnsNotApplicableWithoutHttpCall()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateValidConfig(
            companyCode: "ACME",
            overrides: new Dictionary<string, string> { ["commitTransactions"] = "true" }));

        var result = await harness.Provider.CommitTransactionAsync(new TaxTransactionCommitRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-NO-AVALARA-DOC",
            TransactionId = null,
            CurrencyCode = "USD",
            ShippingAddress = CreateAddress("US", "CA")
        });

        result.Success.ShouldBeTrue();
        result.Skipped.ShouldBeTrue();
        harness.Handler.Requests.ShouldBeEmpty();
    }

    /// <summary>A renewal is charged without asking Avalara. It keeps the tax that was paid, and says what it works out itself.</summary>
    [Theory]
    [InlineData("2.5", "3.1", "3.1")]
    [InlineData("2.5", "2.5", "2.5")]
    // The override was not possible, so Avalara recorded its own tax
    [InlineData("3.1", "3.1", "3.1")]
    [InlineData("2.4", "2.5", "2.4")]
    public async Task CommitTransactionAsync_TaxCollectedWithoutAvalara_RecordsWhatWasPaid(string recorded, string calculated, string expectedTax)
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            $$"""{ "id": 7001, "code": "INV-7001", "status": "Committed", "totalTax": {{recorded}}, "totalTaxCalculated": {{calculated}} }""")));
        await harness.Provider.ConfigureAsync(CreateValidConfig(
            companyCode: "ACME",
            overrides: new Dictionary<string, string> { ["commitTransactions"] = "true" }));

        var result = await harness.Provider.CommitTransactionAsync(CreateCollectedSale());

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.TransactionId.ShouldBe("INV-7001");
        result.ProviderTax.ShouldBe(decimal.Parse(expectedTax, System.Globalization.CultureInfo.InvariantCulture));
        var request = harness.Handler.Requests.ShouldHaveSingleItem();
        request.Uri.AbsolutePath.ShouldBe("/api/v2/transactions/createoradjust");
        using var doc = JsonDocument.Parse(request.Body!);
        var sale = doc.RootElement.GetProperty("createTransactionModel");
        sale.GetProperty("commit").GetBoolean().ShouldBeTrue();
        sale.GetProperty("code").GetString().ShouldBe("INV-7001");
        sale.GetProperty("type").GetString().ShouldBe("SalesInvoice");
        var lines = sale.GetProperty("lines").EnumerateArray().Select(line => (
            Amount: line.GetProperty("amount").GetDecimal(),
            Type: line.GetProperty("taxOverride").GetProperty("type").GetString(),
            Tax: line.GetProperty("taxOverride").GetProperty("taxAmount").GetDecimal())).ToList();
        lines.ShouldBe([(20m, "TaxAmount", 2m), (5m, "TaxAmount", 0.5m)]);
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
    public async Task VoidTransactionAsync_WhenEnabled_VoidsDocumentAndHandlesNotFoundIdempotently()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.NotFound,
            """{ "error": { "code": "EntityNotFoundError", "message": "Document not found." } }""")));

        await harness.Provider.ConfigureAsync(CreateValidConfig(
            companyCode: "ACME",
            overrides: new Dictionary<string, string> { ["commitTransactions"] = "true" }));

        var result = await harness.Provider.VoidTransactionAsync(new TaxTransactionVoidRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-5002",
            TransactionId = "INV-5002"
        });

        result.Success.ShouldBeTrue();
        result.Skipped.ShouldBeFalse();
        harness.Handler.Requests.ShouldHaveSingleItem();
        harness.Handler.Requests[0].Uri.AbsolutePath.ShouldBe("/api/v2/companies/ACME/transactions/INV-5002/void");
    }

    [Fact]
    public async Task RefundTransactionAsync_PartialRefund_SendsPercentageRefundModel()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """{ "id": 6001, "code": "INV-5003-refund-1", "status": "Committed" }""")));

        await harness.Provider.ConfigureAsync(CreateValidConfig(
            companyCode: "ACME",
            overrides: new Dictionary<string, string> { ["commitTransactions"] = "true" }));

        var result = await harness.Provider.RefundTransactionAsync(new TaxTransactionRefundRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-5003",
            OriginalTransactionId = "INV-5003",
            RefundReference = "INV-5003-refund-1",
            CurrencyCode = "USD",
            RefundAmount = 25m,
            OriginalInvoiceTotal = 100m,
            IsFullRefund = false,
            Reason = "Partial return"
        });

        result.Success.ShouldBeTrue();
        result.Skipped.ShouldBeFalse();
        result.TransactionId.ShouldBe("INV-5003-refund-1");

        harness.Handler.Requests.ShouldHaveSingleItem();
        harness.Handler.Requests[0].Uri.AbsolutePath.ShouldBe("/api/v2/companies/ACME/transactions/INV-5003/refund");
        using var doc = JsonDocument.Parse(harness.Handler.Requests[0].Body!);
        doc.RootElement.GetProperty("refundType").GetString().ShouldBe("Percentage");
        doc.RootElement.GetProperty("refundPercentage").GetDecimal().ShouldBe(25m);
        doc.RootElement.GetProperty("refundTransactionCode").GetString().ShouldBe("INV-5003-refund-1");
    }

    /// <summary>After a refusal nothing is recorded. After a server error or a time-out nobody knows.</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.RequestTimeout, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public async Task LifecycleOperations_OnlyAClientErrorIsARefusal(HttpStatusCode status, bool isRefused)
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(status, """{ "error": { "code": "ValidationException", "message": "No." } }""")));
        await harness.Provider.ConfigureAsync(CreateValidConfig(
            companyCode: "ACME",
            overrides: new Dictionary<string, string> { ["commitTransactions"] = "true" }));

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

    /// <summary>The code belongs to one refund: Avalara has it when the answer to an earlier attempt was lost.</summary>
    [Theory]
    [InlineData("DuplicateEntry", true)]
    [InlineData("ValidationException", false)]
    public async Task RefundTransactionAsync_WhenAvalaraRefuses_OnlyADuplicateCountsAsRecorded(string errorCode, bool isRecorded)
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.BadRequest,
            $$"""{ "error": { "code": "{{errorCode}}", "message": "Refused." } }""")));
        await harness.Provider.ConfigureAsync(CreateValidConfig(
            companyCode: "ACME",
            overrides: new Dictionary<string, string> { ["commitTransactions"] = "true" }));

        var result = await harness.Provider.RefundTransactionAsync(new TaxTransactionRefundRequest
        {
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-5004",
            OriginalTransactionId = "INV-5004",
            RefundReference = "INV-5004-refund-1",
            CurrencyCode = "USD",
            RefundAmount = 25m,
            OriginalInvoiceTotal = 100m
        });

        result.Success.ShouldBe(isRecorded);
        result.Skipped.ShouldBeFalse();
        if (isRecorded)
        {
            result.TransactionId.ShouldBe("INV-5004-refund-1");
        }
        else
        {
            result.ErrorMessage!.ShouldContain(errorCode);
        }
    }

    #endregion

    private static TaxCalculationRequest CreateTaxRequest(string countryCode, string? regionCode)
    {
        return new TaxCalculationRequest
        {
            ShippingAddress = CreateAddress(countryCode, regionCode),
            CurrencyCode = "USD",
            LineItems =
            [
                new TaxableLineItem
                {
                    Sku = "TEST-001",
                    Name = "Test Product",
                    Amount = 100m,
                    Quantity = 1
                }
            ]
        };
    }

    private static Address CreateAddress(
        string countryCode,
        string? regionCode,
        string postalCode = "90001",
        string city = "Los Angeles",
        string line1 = "123 Main Street")
    {
        var address = AddressFactory.CreateFromFormData(
            firstName: "Test",
            lastName: "Customer",
            address1: line1,
            address2: null,
            city: city,
            postalCode: postalCode,
            countryCode: countryCode,
            regionCode: regionCode,
            phone: null,
            email: "test@example.com");

        if (regionCode != null)
        {
            address.CountyState.RegionCode = regionCode;
        }

        return address;
    }

    private sealed class ProviderHarness(
        AvalaraTaxProvider provider,
        StubHttpMessageHandler handler,
        HttpClient httpClient,
        Mock<IHttpClientFactory> factoryMock) : IDisposable
    {
        public AvalaraTaxProvider Provider { get; } = provider;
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

            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri!,
                request.Headers.Authorization?.ToString(),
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
