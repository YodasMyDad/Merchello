namespace Merchello.Core.Protocols.Webhooks;

/// <summary>
/// RFC 9421 + RFC 9530 signature headers produced for a UCP HTTP request, webhook, or response.
/// </summary>
public record UcpSignedHttpHeaders
{
    public required string SignatureInput { get; init; }

    public required string Signature { get; init; }

    public string? ContentDigest { get; init; }

    public required string KeyId { get; init; }
}
