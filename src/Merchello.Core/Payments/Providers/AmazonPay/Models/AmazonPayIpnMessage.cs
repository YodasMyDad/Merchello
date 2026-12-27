using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.AmazonPay.Models;

/// <summary>
/// Inner JSON payload contained within the AWS SNS <c>Message</c> field for Amazon Pay IPNs.
/// </summary>
internal sealed class AmazonPayIpnMessage
{
    [JsonPropertyName("MerchantID")]
    public string? MerchantId { get; init; }

    [JsonPropertyName("ObjectType")]
    public string? ObjectType { get; init; }

    [JsonPropertyName("ObjectId")]
    public string? ObjectId { get; init; }

    [JsonPropertyName("ChargePermissionId")]
    public string? ChargePermissionId { get; init; }

    [JsonPropertyName("NotificationType")]
    public string? NotificationType { get; init; }

    [JsonPropertyName("NotificationId")]
    public string? NotificationId { get; init; }

    [JsonPropertyName("NotificationVersion")]
    public string? NotificationVersion { get; init; }

    // Optional fields populated by the backoffice test webhook simulator
    [JsonPropertyName("State")]
    public string? State { get; init; }

    [JsonPropertyName("Amount")]
    public decimal? Amount { get; init; }

    [JsonPropertyName("CurrencyCode")]
    public string? CurrencyCode { get; init; }

    [JsonPropertyName("MerchantReferenceId")]
    public string? MerchantReferenceId { get; init; }

    [JsonPropertyName("ChargeId")]
    public string? ChargeId { get; init; }

    [JsonPropertyName("Resolution")]
    public string? Resolution { get; init; }
}
