using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Refund record returned inside <see cref="TaxJarRefundTransactionResponse"/>.
/// </summary>
public class TaxJarRefundTransactionRecord
{
    [JsonPropertyName("transaction_id")]
    public string? TransactionId { get; set; }
}
