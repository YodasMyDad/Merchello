using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Text that cannot be right gets a warning in the preview and is still imported.
/// </summary>
[Collection("Integration Tests")]
public class DataSyncTextCellTests : IClassFixture<ServiceTestFixture>
{
    private readonly DataSyncTestRunner _runner;

    public DataSyncTextCellTests(ServiceTestFixture fixture)
    {
        fixture.ResetDatabase();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData("5012345678900", false)]
    [InlineData("012345678905", false)]
    [InlineData("5012345678901", true)]
    [InlineData("5.01235E+12", true)]
    [InlineData("5E+12", true)]
    [InlineData("1234567", false)] // A number of the shop itself
    [InlineData("ABC-5E12", false)]
    [InlineData("12345678905", true)] // UPC 012345678905
    [InlineData("1234565", true)] // EAN-8 01234565
    public void Barcode(string value, bool isWrong) =>
        (DataSyncTextCellCheck.FindBarcodeProblem(value) != null).ShouldBe(isWrong);

    [Theory]
    [InlineData("610910", false)]
    [InlineData("6109.10.0040", false)]
    [InlineData("6109", false)]
    [InlineData("0101 21", false)]
    [InlineData("10121", true)]
    [InlineData("6109.1", true)]
    [InlineData("T-shirt", true)]
    [InlineData("12", true)]
    public void HsCode(string value, bool isWrong) =>
        (DataSyncTextCellCheck.FindHsCodeProblem(value) != null).ShouldBe(isWrong);

    [Theory]
    [InlineData("6109.1", "at the end")]
    [InlineData("10121", "at the start")]
    [InlineData("101.21", "at the start")]
    public void AnHsCode_SaysWhereTheZeroWas(string value, string where) =>
        DataSyncTextCellCheck.FindHsCodeProblem(value).ShouldNotBeNull().ShouldContain(where);

    [Theory]
    [InlineData("SW1A 1AA", "GB", false)]
    [InlineData("SW1A\u00A01AA", "GB", false)]
    [InlineData("100\u20110001", "JP", false)] // Non-breaking hyphen
    [InlineData("\uFF11\uFF10\uFF10-\uFF10\uFF10\uFF10\uFF11", "JP", false)]
    [InlineData("01.310-100", "BR", false)]
    [InlineData("01310-100", "BR", false)]
    [InlineData("01.310-100", "DE", true)]
    [InlineData("1310100", "BR", true)]
    [InlineData("600001", "JP", true)]
    [InlineData("1010", "AT", false)]
    [InlineData("00-001", "PL", false)]
    [InlineData("1234 AB", "NL", false)]
    [InlineData("D02 X285", "IE", false)]
    [InlineData("AD500", "AD", false)]
    [InlineData("12345-6789", "SA", false)]
    [InlineData("1000", "TR", true)]
    [InlineData("8001", "ES", true)]
    [InlineData("1001", "HR", true)]
    [InlineData("1001", "UA", true)]
    [InlineData("1001", "EE", true)]
    [InlineData("1001", "LT", true)]
    [InlineData("1001", "KR", true)]
    [InlineData("02134", "US", false)]
    [InlineData("02134-1000", "us", false)]
    [InlineData("2134", "US", true)]
    [InlineData("1067", "DE", true)]
    [InlineData("1067", "NL", false)]
    [InlineData("1067", null, false)]
    [InlineData("〒100-0001", "JP", false)]
    [InlineData("shopper@example.com", "GB", true)]
    [InlineData("2134.0", "US", true)]
    [InlineData("--", "GB", true)]
    public void PostalCode(string value, string? country, bool isWrong) =>
        (DataSyncTextCellCheck.FindPostalCodeProblem(value, country) != null).ShouldBe(isWrong);

    [Theory]
    [InlineData(DataSyncEntityType.Products, "Handle,Title,Variant SKU,Variant Price,Variant Barcode,HS Code\na,A,A-1,5,5.01235E+12,shirt\nb,B,B-1,5,'5012345678900,6109.10\n", "VariantBarcode HsCode")]
    [InlineData(DataSyncEntityType.Customers, "First Name,Last Name,Email,Default Address Country Code,Default Address Zip\nA,B,a@example.com,US,2134\nC,D,c@example.com,US,'02134\n", "AddressPostalCode")]
    public async Task ThePreviewWarns_AndTheFileCanStillBeImported(DataSyncEntityType type, string csv, string fields)
    {
        var validation = (await _runner.PreviewAsync(type, csv)).Validation!;

        var issues = validation.Issues.Where(i => i.Code == "unlikely_text").ToList();
        issues.Select(i => i.Field).ShouldBe(fields.Split(' '), ignoreOrder: true);
        issues.ShouldAllBe(i => i.Severity == DataSyncIssueSeverity.Warning && i.RowNumber == issues[0].RowNumber);
        (validation.IsValid, validation.ErrorCount).ShouldBe((true, 0));
    }
}
