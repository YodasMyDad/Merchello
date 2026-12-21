using System.Text.Json.Serialization;

namespace Merchello.Core.Reporting.Services.Parameters;

/// <summary>
/// Stock health filter for the Inventory Valuation &amp; Health report.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InventoryHealthFilter
{
    All,
    LowStock,
    OutOfStock,
    DeadStock,
    Healthy
}
