using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Response wrapper for TaxJar API v2 <c>POST/PUT/DELETE /v2/transactions/orders</c>.
/// </summary>
public class TaxJarOrderTransactionResponse
{
    [JsonPropertyName("order")]
    public TaxJarOrderTransactionRecord? Order { get; set; }
}
