using System.Text.Json;

namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;

/// <summary>
/// Configurable column mapping for CSV generation.
/// Allows suppliers to define their own column order and headers.
/// </summary>
public record CsvColumnMapping
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    /// Ordered list of columns to include.
    /// Keys are internal field names, values are output column headers.
    /// </summary>
    public Dictionary<string, string> Columns { get; init; } = new()
    {
        ["OrderNumber"] = "Order Number",
        ["Sku"] = "SKU",
        ["ProductName"] = "Product Name",
        ["Quantity"] = "Quantity",
        ["UnitPrice"] = "Unit Price",
        ["RecipientName"] = "Ship To Name",
        ["Company"] = "Company",
        ["AddressOne"] = "Address Line 1",
        ["AddressTwo"] = "Address Line 2",
        ["TownCity"] = "City",
        ["CountyState"] = "State/Province",
        ["PostalCode"] = "Postal Code",
        ["CountryCode"] = "Country",
        ["Phone"] = "Phone"
    };

    /// <summary>
    /// Static columns to add to every row.
    /// Keys are column headers, values are the fixed values.
    /// </summary>
    public Dictionary<string, string> StaticColumns { get; init; } = [];

    /// <summary>
    /// Optional custom filename template for generated CSV files.
    /// Supports {OrderNumber}, {OrderId}, {Date}, and {Date:&lt;format&gt;}.
    /// When null or whitespace, defaults to {OrderNumber}-{OrderId:N}.csv.
    /// </summary>
    public string? FileNameTemplate { get; init; }

    /// <summary>
    /// When true, wraps every CSV field (including headers and empty values) in double quotes.
    /// Defaults to false (conditional quoting when values contain commas, quotes, or newlines).
    /// </summary>
    public bool QuoteAllFields { get; init; } = false;

    /// <summary>
    /// When true, prepends a UTF-8 BOM (0xEF 0xBB 0xBF) for Excel compatibility.
    /// Defaults to true.
    /// </summary>
    public bool IncludeUtf8Bom { get; init; } = true;

    /// <summary>
    /// When true, prefixes values starting with spreadsheet formula characters (=, +, -, @, tab, CR, LF)
    /// with a single quote to protect against spreadsheet formula injection.
    /// Disable only when sending CSVs to automated parsers that require raw leading characters (e.g., +44 phone numbers).
    /// Defaults to true.
    /// </summary>
    public bool SanitizeFormulas { get; init; } = true;

    /// <summary>
    /// Gets the default column mapping.
    /// </summary>
    public static CsvColumnMapping Default => new();

    /// <summary>
    /// Parses a column mapping from JSON.
    /// </summary>
    public static CsvColumnMapping? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<CsvColumnMapping>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Serializes the column mapping to JSON.
    /// </summary>
    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
}
