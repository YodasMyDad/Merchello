using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// TaxJar API v2 tax calculation request payload (<c>POST /v2/taxes</c>).
/// </summary>
public class TaxJarTaxRequest
{
    [JsonPropertyName("from_country")]
    public required string FromCountry { get; init; }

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

    [JsonPropertyName("amount")]
    public decimal? Amount { get; init; }

    [JsonPropertyName("shipping")]
    public decimal Shipping { get; init; }

    [JsonPropertyName("line_items")]
    public List<TaxJarLineItemRequest>? LineItems { get; init; }

    [JsonPropertyName("nexus_addresses")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<TaxJarNexusAddress>? NexusAddresses { get; init; }

    [JsonPropertyName("customer_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CustomerId { get; init; }

    [JsonPropertyName("exemption_type")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExemptionType { get; init; }
}
