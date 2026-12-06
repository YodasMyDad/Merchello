namespace Merchello.Core.Protocols;

/// <summary>
/// HTTP headers used by UCP v2026-08-25, RFC 9421, RFC 9530, and Standard Webhooks.
/// </summary>
public static class ProtocolHeaders
{
    public const string UcpAgent = "UCP-Agent";
    public const string ContentType = "Content-Type";
    public const string IdempotencyKey = "Idempotency-Key";
    public const string RequestId = "Request-Id";
    public const string SignatureInput = "Signature-Input";
    public const string Signature = "Signature";
    public const string ContentDigest = "Content-Digest";
    public const string SignatureAgent = "Signature-Agent";
    public const string WebhookId = "Webhook-Id";
    public const string WebhookTimestamp = "Webhook-Timestamp";
    public const string RequestSignature = "Request-Signature";
    public const string ApiKey = "X-API-Key";
}
