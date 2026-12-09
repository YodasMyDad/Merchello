using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Refund transaction payload for TaxJar API v2 <c>POST /v2/transactions/refunds</c>.
/// Per TaxJar v2 specification, monetary values (<c>amount</c>, <c>shipping</c>, <c>sales_tax</c>) must be negative.
/// </summary>
public class TaxJarRefundTransactionRequest
{
    [JsonPropertyName("transaction_id")]
    public required string TransactionId { get; init; }

    [JsonPropertyName("transaction_reference_id")]
    public required string TransactionReferenceId { get; init; }

    [JsonPropertyName("transaction_date")]
    public required string TransactionDate { get; init; }

    [JsonPropertyName("from_country")]
    public string? FromCountry { get; init; }

    [JsonPropertyName("from_zip")]
    public string? FromZip { get; init; }

    [JsonPropertyName("from_state")]
    public string? FromState { get; init; }

    [JsonPropertyName("from_city")]
    public string? FromCity { get; init; }

    [JsonPropertyName("from_street")]
    public string? FromStreet { get; init; }

    [JsonPropertyName("to_country")]
    public required string ToCountry { get; init; }

    [JsonPropertyName("to_zip")]
    public string? ToZip { get; init; }

    [JsonPropertyName("to_state")]
    public string? ToState { get; init; }

    [JsonPropertyName("to_city")]
    public string? ToCity { get; init; }

    [JsonPropertyName("to_street")]
    public string? ToStreet { get; init; }

    /// <summary>
    /// Negative refund amount including refunded shipping, excluding refunded sales tax.
    /// </summary>
    [JsonPropertyName("amount")]
    public decimal Amount { get; init; }

    /// <summary>
    /// Negative refunded shipping amount.
    /// </summary>
    [JsonPropertyName("shipping")]
    public decimal Shipping { get; init; }

    /// <summary>
    /// Negative refunded sales tax amount.
    /// </summary>
    [JsonPropertyName("sales_tax")]
    public decimal SalesTax { get; init; }

    [JsonPropertyName("customer_id")]
    public string? CustomerId { get; init; }
}
