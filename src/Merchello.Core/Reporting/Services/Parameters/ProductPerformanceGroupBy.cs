using System.Text.Json.Serialization;

namespace Merchello.Core.Reporting.Services.Parameters;

/// <summary>
/// Grouping axis for the Product &amp; SKU Performance report.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProductPerformanceGroupBy
{
    Sku,
    Product,
    Collection,
    Vendor
}
