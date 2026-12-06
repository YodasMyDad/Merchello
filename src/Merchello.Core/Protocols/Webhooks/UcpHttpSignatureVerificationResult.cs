namespace Merchello.Core.Protocols.Webhooks;

/// <summary>
/// Result of verifying an RFC 9421 HTTP Message Signature and RFC 9530 Content-Digest.
/// </summary>
public class UcpHttpSignatureVerificationResult
{
    public required bool IsValid { get; init; }

    public string? ErrorCode { get; init; }

    public int StatusCode { get; init; } = 200;

    public string? ErrorMessage { get; init; }

    public string? MatchedKeyId { get; init; }

    public string? MatchedLabel { get; init; }

    public bool IsKeyNotFound => string.Equals(ErrorCode, ProtocolErrorCodes.KeyNotFound, StringComparison.Ordinal);

    public static UcpHttpSignatureVerificationResult Valid(string keyId, string label) => new()
    {
        IsValid = true,
        StatusCode = 200,
        MatchedKeyId = keyId,
        MatchedLabel = label
    };

    public static UcpHttpSignatureVerificationResult Failed(string errorCode, string message, int statusCode) => new()
    {
        IsValid = false,
        ErrorCode = errorCode,
        ErrorMessage = message,
        StatusCode = statusCode
    };
}
