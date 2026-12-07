namespace Merchello.Core.DataSync.Dtos;

public class DataSyncFileHealthDto
{
    public string DetectedEncoding { get; set; } = "UTF-8";
    public bool HasBom { get; set; }
    public bool IsValidUtf8 { get; set; } = true;
    public string DetectedDelimiter { get; set; } = ",";
    public bool HasMixedLineEndings { get; set; }
    public bool HasNulBytes { get; set; }
    public int ReplacementCharCount { get; set; }
    public int MojibakeHitCount { get; set; }
    public int InvisibleUnicodeCount { get; set; }
    public int LeadingApostropheCount { get; set; }
    public int ScientificNotationCount { get; set; }
    public int WidthMismatchRowCount { get; set; }
    public bool UnclosedQuoteDetected { get; set; }
    public List<string> DuplicateHeaders { get; set; } = [];
    public int EmbeddedShopifyCdnImageCount { get; set; }
    public List<DataSyncAutoFixSuggestionDto> Suggestions { get; set; } = [];
}
