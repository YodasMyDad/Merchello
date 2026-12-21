using System.Text.Json.Serialization;

namespace Merchello.Core.Reporting.Services.Parameters;

/// <summary>
/// Bucket granularity for analytics time series charts and sparklines.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TimeSeriesGranularity
{
    /// <summary>
    /// Automatically chooses Hourly (1 day), Daily (2-90 days), Weekly (91-365 days), or Monthly (&gt;365 days).
    /// </summary>
    Auto,

    /// <summary>
    /// Group points by hour (UTC).
    /// </summary>
    Hourly,

    /// <summary>
    /// Group points by calendar day (UTC).
    /// </summary>
    Daily,

    /// <summary>
    /// Group points by 7-day week bucket starting on Monday.
    /// </summary>
    Weekly,

    /// <summary>
    /// Group points by calendar month.
    /// </summary>
    Monthly
}
