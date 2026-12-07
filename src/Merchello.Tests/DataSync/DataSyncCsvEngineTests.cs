using System.Text;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

public class DataSyncCsvEngineTests
{
    private readonly DataSyncCsvEngine _engine = new();

    [Fact]
    public void ParseAndInspectBytes_DetectsWindows1252AndTranscodesToUtf8()
    {
        // Windows-1252 bytes for "Handle,Title\nbelt,Caf\xE9 \x80 19.99" (é = 0xE9, € = 0x80)
        var bytes = new byte[]
        {
            (byte)'H', (byte)'a', (byte)'n', (byte)'d', (byte)'l', (byte)'e', (byte)',',
            (byte)'T', (byte)'i', (byte)'t', (byte)'l', (byte)'e', (byte)'\n',
            (byte)'b', (byte)'e', (byte)'l', (byte)'t', (byte)',',
            (byte)'C', (byte)'a', (byte)'f', 0xE9, (byte)' ', 0x80, (byte)'1', (byte)'9', (byte)'.', (byte)'9', (byte)'9'
        };

        var doc = _engine.ParseAndInspectBytes(bytes);

        doc.FileHealth.DetectedEncoding.ShouldBe("Windows-1252");
        doc.FileHealth.IsValidUtf8.ShouldBeFalse();
        doc.Rows.Count.ShouldBe(1);
        doc.Rows[0]["Title"].ShouldBe("Café €19.99");
    }

    [Fact]
    public void RepairMojibake_FixesDoubleEncodedUtf8_WithoutFalsePositivesOnPortugueseOrMacrons()
    {
        // Valid Portuguese, macrons, and 4-byte emoji MUST NOT be altered
        const string validMultilingual = "São Paulo, João, Ryūjin, Rōnin, München, François 🥋";
        var untouched = _engine.RepairMojibake(validMultilingual, out var validHits);
        validHits.ShouldBe(0);
        untouched.ShouldBe(validMultilingual);

        // Actual UTF-8 interpreted as CP1252 mojibake MUST be repaired cleanly
        // "Café — don’t Ryūjin 🥋" mis-decoded as CP1252
        const string mojibake = "CafÃ© â€” donâ€™t RyÅ«jin ðŸ¥‹";
        var repaired = _engine.RepairMojibake(mojibake, out var hits);
        hits.ShouldBe(5);
        repaired.ShouldBe("Café — don’t Ryūjin 🥋");
    }

    [Fact]
    public void ParseAndInspectBytes_DetectsSemicolonDelimiter_LeadingApostrophe_Nbsp_AndEmbeddedShopifyCdn()
    {
        var csv = "Handle;Title;Phone;Variant Barcodes;Body (HTML)\n" +
                  "belt-1;\"Belt\u00A0Pro\";'+44 7700 900123;5.06E+12;\"<p><img src=\"\"https://cdn.shopify.com/s/files/1/size.png\"\"></p>\"\n";
        var bytes = Encoding.UTF8.GetBytes(csv);

        var inspected = _engine.ParseAndInspectBytes(bytes);
        inspected.FileHealth.DetectedDelimiter.ShouldBe(";");
        inspected.FileHealth.InvisibleUnicodeCount.ShouldBe(1);
        inspected.FileHealth.LeadingApostropheCount.ShouldBe(1);
        inspected.FileHealth.ScientificNotationCount.ShouldBe(1);
        inspected.FileHealth.EmbeddedShopifyCdnImageCount.ShouldBe(1);

        var fixedDoc = _engine.ParseAndInspectBytes(bytes, new DataSyncImportOptionsDto
        {
            EnabledAutoFixes =
            [
                DataSyncAutoFixCodes.CleanInvisibleUnicode,
                DataSyncAutoFixCodes.StripLeadingApostrophes
            ]
        });

        fixedDoc.Rows[0]["Title"].ShouldBe("Belt Pro");
        fixedDoc.Rows[0]["Phone"].ShouldBe("+44 7700 900123");
    }

    [Fact]
    public void ParseAndInspectBytes_DetectsUnclosedQuoteAndAppliesCellOverrides()
    {
        var bytes = Encoding.UTF8.GetBytes("Handle,Title\nbelt-1,\"Unclosed title\n");
        var doc = _engine.ParseAndInspectBytes(bytes, overrides:
        [
            new DataSyncCellOverrideDto { RowNumber = 2, ColumnName = "Title", Value = "Fixed Title" }
        ]);

        doc.FileHealth.UnclosedQuoteDetected.ShouldBeTrue();
        doc.Rows[0]["Title"].ShouldBe("Fixed Title");
    }

    [Fact]
    public void NormalizeOptionValue_CleansSlugifiedSizesAndColorsWithoutAlteringNormalLabels()
    {
        _engine.NormalizeOptionValue("a-1").ShouldBe("A1");
        _engine.NormalizeOptionValue("a-2l").ShouldBe("A2L");
        _engine.NormalizeOptionValue("white").ShouldBe("White");
        _engine.NormalizeOptionValue("royal-blue").ShouldBe("Royal Blue");
        _engine.NormalizeOptionValue("A2").ShouldBe("A2");
        _engine.NormalizeOptionValue("Brown / Black").ShouldBe("Brown / Black");
    }

    [Fact]
    public void FormatCsvCell_NeutralizesExcelFormulasWhilePreservingSignedNumbers()
    {
        _engine.FormatCsvCell("=CMD|' /C calc'!A0").ShouldBe("'=CMD|' /C calc'!A0");
        _engine.FormatCsvCell("@SUM(A1:A2)").ShouldBe("'@SUM(A1:A2)");
        _engine.FormatCsvCell("+44 7700 900123").ShouldBe("'+44 7700 900123");
        _engine.FormatCsvCell("-12.50").ShouldBe("-12.50");
    }
}
