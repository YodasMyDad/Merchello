using System.Text.Json.Serialization;

namespace Merchello.Core.Reporting.Services.Parameters;

/// <summary>
/// Dimensional slice axis for the Dimensional Sales report.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SalesDimension
{
    Channel,
    Store,
    Market,
    Country,
    Currency,
    PaymentProvider,
    DiscountCode,
    Vendor,
    UtmSource,
    UtmSourceMedium,
    UtmCampaign,
    Referrer
}
