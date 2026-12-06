using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Quickpay.Models;

/// <summary>
/// Operation entry on a Quickpay payment resource (authorize, capture, refund, cancel).
/// </summary>
internal sealed class QuickpayOperation
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("amount")]
    public long Amount { get; set; }

    [JsonPropertyName("pending")]
    public bool Pending { get; set; }

    [JsonPropertyName("qp_status_code")]
    public string? QpStatusCode { get; set; }

    [JsonPropertyName("qp_status_msg")]
    public string? QpStatusMsg { get; set; }

    [JsonPropertyName("aq_status_code")]
    public string? AqStatusCode { get; set; }

    [JsonPropertyName("aq_status_msg")]
    public string? AqStatusMsg { get; set; }
}
