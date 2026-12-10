using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Order transaction payload for TaxJar API v2 <c>POST /v2/transactions/orders</c>
/// and <c>PUT /v2/transactions/orders/{transaction_id}</c>.
/// </summary>
public class TaxJarOrderTransactionRequest
{
    [JsonPropertyName("transaction_id")]
    public required string TransactionId { get; init; }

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
    /// Total amount of the order including shipping, excluding sales tax (per TaxJar v2 specification).
    /// </summary>
    [JsonPropertyName("amount")]
    public decimal Amount { get; init; }

    [JsonPropertyName("shipping")]
    public decimal Shipping { get; init; }

    [JsonPropertyName("sales_tax")]
    public decimal SalesTax { get; init; }

    [JsonPropertyName("customer_id")]
    public string? CustomerId { get; init; }

    [JsonPropertyName("exemption_type")]
    public string? ExemptionType { get; init; }

    [JsonPropertyName("line_items")]
    public List<TaxJarOrderTransactionLineItem>? LineItems { get; init; }
}
