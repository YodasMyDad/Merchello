namespace Merchello.Core.Warehouses.Dtos;

/// <summary>
/// Per-supplier CSV settings for Supplier Direct Email (with CSV attachment) and FTP/SFTP deliveries.
/// </summary>
public class CsvDeliverySettingsDto
{
    /// <summary>
    /// Ordered mapping of field key to output header label.
    /// </summary>
    public Dictionary<string, string>? Columns { get; set; }

    /// <summary>
    /// Static columns to append to each CSV row (header/value).
    /// </summary>
    public Dictionary<string, string>? StaticColumns { get; set; }

    /// <summary>
    /// Optional filename template (e.g., Belts_{OrderNumber}.csv).
    /// Supports {OrderNumber}, {OrderId}, {Date}, and {Date:&lt;format&gt;}.
    /// </summary>
    public string? FileNameTemplate { get; set; }

    /// <summary>
    /// When true, quotes every CSV field (including headers and empty values).
    /// </summary>
    public bool QuoteAllFields { get; set; }

    /// <summary>
    /// When true, prepends a UTF-8 BOM to generated CSV files.
    /// </summary>
    public bool IncludeUtf8Bom { get; set; } = true;

    /// <summary>
    /// When true, prefixes leading spreadsheet formula characters (=, +, -, @) with a single quote.
    /// </summary>
    public bool SanitizeFormulas { get; set; } = true;
}
