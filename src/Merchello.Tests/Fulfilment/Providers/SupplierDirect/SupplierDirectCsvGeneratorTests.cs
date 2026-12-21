using System.Text;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment.Providers.SupplierDirect;

public class SupplierDirectCsvGeneratorTests
{
    [Fact]
    public void Generate_IncludesUtf8Bom_AndSanitizesFormulaInjection()
    {
        var generator = new SupplierDirectCsvGenerator();
        var request = CreateRequest(sku: "=1+1", productName: "+Test Product");

        var csvBytes = generator.Generate(request);

        csvBytes.Length.ShouldBeGreaterThan(3);
        csvBytes[0].ShouldBe((byte)0xEF);
        csvBytes[1].ShouldBe((byte)0xBB);
        csvBytes[2].ShouldBe((byte)0xBF);

        var csvText = Encoding.UTF8.GetString(csvBytes);
        csvText.ShouldContain("'=1+1");
        csvText.ShouldContain("'+Test Product");
    }

    [Fact]
    public void Generate_RespectsCustomColumnMapping_AndStaticColumns()
    {
        var generator = new SupplierDirectCsvGenerator();
        var request = CreateRequest();
        var mapping = new CsvColumnMapping
        {
            Columns = new Dictionary<string, string>
            {
                ["OrderNumber"] = "Order #",
                ["Sku"] = "Item SKU"
            },
            StaticColumns = new Dictionary<string, string>
            {
                ["Source"] = "Merchello"
            }
        };

        var csvBytes = generator.Generate(request, mapping);
        var csvText = Encoding.UTF8.GetString(csvBytes);
        var lines = csvText
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .ToList();

        lines.Count.ShouldBe(2);
        lines[0].TrimStart('\uFEFF').ShouldBe("Order #,Item SKU,Source");
        lines[1].ShouldContain("ORD-1001,SKU-001,Merchello");
    }

    [Fact]
    public void Generate_QuoteAllFieldsTrue_QuotesHeadersNonEmptyAndEmptyValuesAndEscapesEmbeddedQuotes()
    {
        var generator = new SupplierDirectCsvGenerator();
        var request = CreateRequest(
            sku: "BELT-01",
            productName: "Classic \"Heritage\" Belt",
            addressTwo: null,
            company: "");

        var mapping = new CsvColumnMapping
        {
            QuoteAllFields = true,
            IncludeUtf8Bom = false,
            Columns = new Dictionary<string, string>
            {
                ["OrderNumber"] = "Order \"Ref\"",
                ["ProductName"] = "Product",
                ["Company"] = "Company",
                ["AddressTwo"] = "Address 2"
            }
        };

        var csvBytes = generator.Generate(request, mapping);
        var csvText = Encoding.UTF8.GetString(csvBytes);
        var lines = csvText.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);

        lines.Length.ShouldBe(2);
        lines[0].ShouldBe("\"Order \"\"Ref\"\"\",\"Product\",\"Company\",\"Address 2\"");
        lines[1].ShouldBe("\"ORD-1001\",\"Classic \"\"Heritage\"\" Belt\",\"\",\"\"");
    }

    [Fact]
    public void Generate_IncludeUtf8BomFalse_OmitsBomBytes()
    {
        var generator = new SupplierDirectCsvGenerator();
        var request = CreateRequest();
        var mapping = new CsvColumnMapping
        {
            IncludeUtf8Bom = false,
            Columns = new Dictionary<string, string>
            {
                ["OrderNumber"] = "OrderNumber"
            }
        };

        var csvBytes = generator.Generate(request, mapping);

        csvBytes.Length.ShouldBeGreaterThan(3);
        (csvBytes[0] == 0xEF && csvBytes[1] == 0xBB && csvBytes[2] == 0xBF).ShouldBeFalse();
        Encoding.UTF8.GetString(csvBytes).ShouldStartWith("OrderNumber");
    }

    [Fact]
    public void Generate_SanitizeFormulasToggle_ControlsLeadingFormulaPrefix()
    {
        var generator = new SupplierDirectCsvGenerator();
        var request = CreateRequest(phone: "+447700900123");

        var sanitizedMapping = new CsvColumnMapping
        {
            IncludeUtf8Bom = false,
            SanitizeFormulas = true,
            Columns = new Dictionary<string, string>
            {
                ["Phone"] = "Phone"
            }
        };
        var rawMapping = sanitizedMapping with { SanitizeFormulas = false };

        var sanitizedCsv = Encoding.UTF8.GetString(generator.Generate(request, sanitizedMapping));
        var rawCsv = Encoding.UTF8.GetString(generator.Generate(request, rawMapping));

        sanitizedCsv.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)[1].ShouldBe("'+447700900123");
        rawCsv.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)[1].ShouldBe("+447700900123");
    }

    [Fact]
    public void GenerateFileName_SupportsTemplatesPlaceholdersSanitizationAndFallback()
    {
        var orderId = Guid.Parse("11112222-3333-4444-5555-666677778888");
        var request = CreateRequest(
            orderId: orderId,
            orderNumber: "ORD-2045",
            orderDateUtc: new DateTime(2026, 7, 4, 14, 30, 0, DateTimeKind.Utc));

        SupplierDirectCsvGenerator.GenerateFileName(request, null)
            .ShouldBe($"ORD-2045-{orderId:N}.csv");
        SupplierDirectCsvGenerator.GenerateFileName(request, "Belts_{OrderNumber}.csv")
            .ShouldBe("Belts_ORD-2045.csv");
        SupplierDirectCsvGenerator.GenerateFileName(request, "Belts_{OrderNumber}_{Date}")
            .ShouldBe("Belts_ORD-2045_2026-07-04.csv");
        SupplierDirectCsvGenerator.GenerateFileName(request, "Belts_{Date:dd-MM-yyyy}_{OrderId:N}.csv")
            .ShouldBe($"Belts_04-07-2026_{orderId:N}.csv");
        SupplierDirectCsvGenerator.GenerateFileName(request, "Belts_{OrderId}.csv")
            .ShouldBe($"Belts_{orderId:N}.csv");
        SupplierDirectCsvGenerator.GenerateFileName(request, "../unsafe/path/{OrderNumber}")
            .ShouldBe("unsafe_path_ORD-2045.csv");
        SupplierDirectCsvGenerator.GenerateFileName(request, "../../../.csv")
            .ShouldBe($"ORD-2045-{orderId:N}.csv");
    }

    [Fact]
    public void Generate_ResolvesCountyStateNameCountyStateFallbackCountryNameAndOrderDate()
    {
        var generator = new SupplierDirectCsvGenerator();
        var request = CreateRequest(
            orderDateUtc: new DateTime(2026, 11, 9, 8, 15, 0, DateTimeKind.Utc),
            countyState: null,
            countyStateName: "Kent",
            countryCode: "GB",
            countryName: "United Kingdom");

        var mapping = new CsvColumnMapping
        {
            IncludeUtf8Bom = false,
            Columns = new Dictionary<string, string>
            {
                ["OrderDate"] = "OrderDate",
                ["CountyState"] = "CountyState",
                ["CountyStateName"] = "CountyStateName",
                ["CountryCode"] = "CountryCode",
                ["CountryName"] = "CountryName"
            }
        };

        var lines = Encoding.UTF8.GetString(generator.Generate(request, mapping))
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);

        lines[0].ShouldBe("OrderDate,CountyState,CountyStateName,CountryCode,CountryName");
        lines[1].ShouldBe("2026-11-09,Kent,Kent,GB,United Kingdom");

        // When CountryName is absent, falls back to CountryCode
        var fallbackRequest = request with
        {
            ShippingAddress = request.ShippingAddress with
            {
                CountyState = "CA",
                CountyStateName = null,
                CountryName = null
            }
        };
        var fallbackLines = Encoding.UTF8.GetString(generator.Generate(fallbackRequest, mapping))
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);

        fallbackLines[1].ShouldBe("2026-11-09,CA,CA,GB,GB");
    }

    [Fact]
    public void Generate_EasyCsvStrictElevenColumnOrder_OutputsExactQuotedRowsWithoutBomOrFormulaPrefix()
    {
        var generator = new SupplierDirectCsvGenerator();
        var request = new FulfilmentOrderRequest
        {
            OrderId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
            OrderNumber = "BELT-5001",
            OrderDateUtc = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc),
            ShippingAddress = new FulfilmentAddress
            {
                Name = "Jane \"J.\" Doe",
                AddressOne = "42 High Street",
                AddressTwo = null,
                TownCity = "Maidstone",
                CountyState = "Kent",
                CountyStateName = "Kent",
                PostalCode = "ME14 1AA",
                CountryCode = "GB",
                CountryName = "United Kingdom",
                Phone = "+447700900123"
            },
            LineItems =
            [
                new FulfilmentLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    Sku = "BELT-BLK-34",
                    Name = "Leather Belt 34\"",
                    Quantity = 2,
                    UnitPrice = 45.00m
                },
                new FulfilmentLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    Sku = "BELT-BRN-36",
                    Name = "Leather Belt 36\"",
                    Quantity = 1,
                    UnitPrice = 45.00m
                }
            ]
        };

        var mapping = new CsvColumnMapping
        {
            FileNameTemplate = "Belts_{OrderNumber}.csv",
            QuoteAllFields = true,
            IncludeUtf8Bom = false,
            SanitizeFormulas = false,
            Columns = new Dictionary<string, string>
            {
                ["OrderNumber"] = "Order Number",
                ["OrderDate"] = "Order Date",
                ["Sku"] = "SKU",
                ["Quantity"] = "Quantity",
                ["RecipientName"] = "Recipient",
                ["AddressOne"] = "Address 1",
                ["AddressTwo"] = "Address 2",
                ["TownCity"] = "City",
                ["CountyStateName"] = "County",
                ["PostalCode"] = "Postcode",
                ["CountryName"] = "Country",
                ["Phone"] = "Phone"
            }
        };

        // Keep strict 11 columns (without OrderDate) to match real-world 11-column parser layout
        mapping.Columns.Remove("OrderDate");
        mapping.Columns.Count.ShouldBe(11);

        var bytes = generator.Generate(request, mapping);
        (bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF).ShouldBeFalse();

        var lines = Encoding.UTF8.GetString(bytes)
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);

        lines.Length.ShouldBe(3);
        lines[0].ShouldBe(
            "\"Order Number\",\"SKU\",\"Quantity\",\"Recipient\",\"Address 1\",\"Address 2\",\"City\",\"County\",\"Postcode\",\"Country\",\"Phone\"");
        lines[1].ShouldBe(
            "\"BELT-5001\",\"BELT-BLK-34\",\"2\",\"Jane \"\"J.\"\" Doe\",\"42 High Street\",\"\",\"Maidstone\",\"Kent\",\"ME14 1AA\",\"United Kingdom\",\"+447700900123\"");
        lines[2].ShouldBe(
            "\"BELT-5001\",\"BELT-BRN-36\",\"1\",\"Jane \"\"J.\"\" Doe\",\"42 High Street\",\"\",\"Maidstone\",\"Kent\",\"ME14 1AA\",\"United Kingdom\",\"+447700900123\"");
    }

    private static FulfilmentOrderRequest CreateRequest(
        string sku = "SKU-001",
        string productName = "Product A",
        Guid? orderId = null,
        string orderNumber = "ORD-1001",
        DateTime? orderDateUtc = null,
        string? company = null,
        string? addressTwo = null,
        string? countyState = null,
        string? countyStateName = null,
        string countryCode = "GB",
        string? countryName = null,
        string? phone = null)
    {
        return new FulfilmentOrderRequest
        {
            OrderId = orderId ?? Guid.NewGuid(),
            OrderNumber = orderNumber,
            OrderDateUtc = orderDateUtc,
            ShippingAddress = new FulfilmentAddress
            {
                Name = "Test Customer",
                Company = company,
                AddressOne = "123 Test Street",
                AddressTwo = addressTwo,
                TownCity = "London",
                CountyState = countyState,
                CountyStateName = countyStateName,
                PostalCode = "SW1A 1AA",
                CountryCode = countryCode,
                CountryName = countryName,
                Phone = phone
            },
            LineItems =
            [
                new FulfilmentLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    Sku = sku,
                    Name = productName,
                    Quantity = 2,
                    UnitPrice = 19.99m
                }
            ],
            ExtendedData = new Dictionary<string, object>()
        };
    }
}
