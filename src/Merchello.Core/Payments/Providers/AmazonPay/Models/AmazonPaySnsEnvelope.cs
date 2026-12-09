using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.AmazonPay.Models;

/// <summary>
/// AWS SNS HTTP/HTTPS webhook envelope delivered by Amazon Pay IPNs.
/// </summary>
internal sealed class AmazonPaySnsEnvelope
{
    [JsonPropertyName("Type")]
    public string? Type { get; init; }

    [JsonPropertyName("MessageId")]
    public string? MessageId { get; init; }

    [JsonPropertyName("TopicArn")]
    public string? TopicArn { get; init; }

    [JsonPropertyName("Subject")]
    public string? Subject { get; init; }

    [JsonPropertyName("Message")]
    public string? Message { get; init; }

    [JsonPropertyName("Timestamp")]
    public string? Timestamp { get; init; }

    [JsonPropertyName("SignatureVersion")]
    public string? SignatureVersion { get; init; }

    [JsonPropertyName("Signature")]
    public string? Signature { get; init; }

    [JsonPropertyName("SigningCertURL")]
    public string? SigningCertUrl { get; init; }

    [JsonPropertyName("SubscribeURL")]
    public string? SubscribeUrl { get; init; }

    [JsonPropertyName("Token")]
    public string? Token { get; init; }
}
