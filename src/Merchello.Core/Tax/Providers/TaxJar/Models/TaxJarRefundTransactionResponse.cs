using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Response wrapper for TaxJar API v2 <c>POST /v2/transactions/refunds</c>.
/// </summary>
public class TaxJarRefundTransactionResponse
{
    [JsonPropertyName("refund")]
    public TaxJarRefundTransactionRecord? Refund { get; set; }
}
