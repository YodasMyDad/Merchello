using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Order record returned inside <see cref="TaxJarOrderTransactionResponse"/>.
/// </summary>
public class TaxJarOrderTransactionRecord
{
    [JsonPropertyName("transaction_id")]
    public string? TransactionId { get; set; }
}
