using System.Globalization;
using System.Text;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

public class DataSyncCellValueTests
{
    private readonly DataSyncCsvEngine _engine = new();

    [Theory]
    [InlineData("12.50", "12.50")]
    [InlineData("12,50", "12.50")]
    [InlineData("12,5", "12.5")]
    [InlineData("0,125", "0.125")]
    [InlineData("1234,567", "1234.567")]
    [InlineData("1.250,00", "1250.00")]
    [InlineData("1,250.00", "1250.00")]
    [InlineData("1.234.567", "1234567")]
    [InlineData("1,234,567", "1234567")]
    [InlineData("1 250,00", "1250.00")]
    [InlineData("1\u00A0250,00", "1250.00")]
    [InlineData("1\u202F250,00", "1250.00")]
    [InlineData("1'250.00", "1250.00")]
    [InlineData("-12,50", "-12.50")]
    [InlineData(".5", "0.5")]
    [InlineData("12.", "12")]
    // Two readings are possible. A single dot is always the decimal point (our exports and Shopify's write numbers
    // that way). A single comma followed by exactly three digits separates thousands.
    [InlineData("1,250", "1250")]
    [InlineData("1.250", "1.250")]
    public void GetDecimal_ReadsNumbersFromEveryCulture(string cell, string expected) =>
        Row(cell).GetDecimal("VariantPrice").ShouldBe(decimal.Parse(expected, CultureInfo.InvariantCulture));

    [Theory]
    [InlineData("abc")]
    [InlineData("1,2,3")]
    [InlineData("12,50.00")]
    [InlineData("1.2.3")]
    [InlineData("1,25,0")]
    [InlineData("12 5")]
    [InlineData("1E+3")]
    [InlineData("--5")]
    [InlineData("-")]
    [InlineData("€12.50")]
    public void GetDecimal_DoesNotGuessAtMalformedNumbers(string cell)
    {
        Row(cell).GetDecimal("VariantPrice").ShouldBeNull();
        DataSyncNumberParser.Parse(cell).IsValid.ShouldBeFalse();
    }

    [Theory]
    [InlineData("1,250", true)]
    [InlineData("1.250", true)]
    [InlineData("12,50", false)]
    [InlineData("12.50", false)]
    [InlineData("0.125", false)]
    [InlineData("1,250.00", false)]
    [InlineData("1250", false)]
    public void Parse_FlagsValuesThatCanBeReadTwoWays(string cell, bool ambiguous) =>
        DataSyncNumberParser.Parse(cell).IsAmbiguous.ShouldBe(ambiguous);

    [Theory]
    [InlineData("€12,50", "12.50")]
    [InlineData("1.250,00 €", "1250.00")]
    [InlineData("£1,234.50", "1234.50")]
    [InlineData("$12.50", "12.50")]
    public void StripCurrencySymbols_KeepsTheAmount(string cell, string expected)
    {
        var doc = _engine.ParseAndInspectBytes(
            Encoding.UTF8.GetBytes($"Handle,Variant Price\na,\"{cell}\"\n"),
            new DataSyncImportOptionsDto { EnabledAutoFixes = [DataSyncAutoFixCodes.StripCurrencySymbols] });

        Row(doc.Rows[0]["Variant Price"]).GetDecimal("VariantPrice")
            .ShouldBe(decimal.Parse(expected, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("=SUM(A1)")]
    [InlineData("@handle")]
    [InlineData("+44 7700 900123")]
    [InlineData("- 20% off")]
    [InlineData("-12.50")]
    [InlineData("'=typed apostrophe")]
    [InlineData("''=two typed")]
    [InlineData("'90s band tee")]
    [InlineData("'1984")]
    [InlineData("'n' roll")]
    [InlineData("'+44 typed")]
    [InlineData("Plain, with \"quotes\"\r\nand a line")]
    public void ExportThenImport_ReturnsTheSameText(string value)
    {
        var csv = $"Handle,Title\r\na,{_engine.FormatCsvCell(value)}\r\n";
        var bytes = Encoding.UTF8.GetBytes(csv);
        var fixes = new DataSyncImportOptionsDto
        {
            // Turned on by the session itself as soon as the file contains such a value
            EnabledAutoFixes = [DataSyncAutoFixCodes.StripLeadingApostrophes]
        };

        foreach (var options in new[] { null, fixes })
        {
            var doc = _engine.ParseAndInspectBytes(bytes, options);
            Row(doc.Rows[0]["Title"]).Get("VariantPrice").ShouldBe(value);
        }
    }

    [Fact]
    public void FilesFromTheCurrentRelease_ImportAsBefore()
    {
        // The current release only put an apostrophe in front of formula-like values and left typed ones alone
        Row("'=SUM(A1)").Get("VariantPrice").ShouldBe("=SUM(A1)");
        Row("'90s band tee").Get("VariantPrice").ShouldBe("'90s band tee");

        var doc = _engine.ParseAndInspectBytes(
            Encoding.UTF8.GetBytes("Title,Phone,Postal Code\n'90s band tee,'+44 7700 900123,'02139\n"),
            new DataSyncImportOptionsDto { EnabledAutoFixes = [DataSyncAutoFixCodes.StripLeadingApostrophes] });
        doc.Rows[0]["Title"].ShouldBe("'90s band tee");
        doc.Rows[0]["Phone"].ShouldBe("+44 7700 900123");
        doc.Rows[0]["Postal Code"].ShouldBe("02139");
    }

    private static DataSyncMappedRow Row(string? cell) =>
        new(new DataSyncTableRow(2, new Dictionary<string, string?> { ["Cell"] = cell }),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["VariantPrice"] = "Cell" });
}
