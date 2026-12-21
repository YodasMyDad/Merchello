using System.Text.Json.Serialization;

namespace Merchello.Core.Reporting.Services.Parameters;

/// <summary>
/// Supported report identifiers for streaming CSV/XLSX exports.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportExportType
{
    SalesBreakdown,
    BestSellers,
    TaxLiability,
    ProductPerformance,
    SalesByDimension,
    PaymentReconciliation,
    InventoryValuation,
    CustomerCohorts
}
