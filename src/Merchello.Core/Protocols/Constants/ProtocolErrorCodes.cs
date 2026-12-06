namespace Merchello.Core.Protocols;

/// <summary>
/// Standard UCP v2026-08-25 REST transport and protocol error codes.
/// </summary>
public static class ProtocolErrorCodes
{
    public const string VersionUnsupported = "version_unsupported";
    public const string InvalidProfileUrl = "invalid_profile_url";
    public const string ProfileUnreachable = "profile_unreachable";
    public const string ProfileMalformed = "profile_malformed";
    public const string ProfileNotTrusted = "profile_not_trusted";
    public const string SignatureMissing = "signature_missing";
    public const string SignatureInvalid = "signature_invalid";
    public const string KeyNotFound = "key_not_found";
    public const string DigestMismatch = "digest_mismatch";
    public const string AlgorithmUnsupported = "algorithm_unsupported";
    public const string IdempotencyConflict = "idempotency_conflict";
    public const string IdempotencyKeyRequired = "idempotency_key_required";
    public const string IdempotencyInProgress = "idempotency_in_progress";
    public const string RequestTooLarge = "request_too_large";
    public const string RateLimitExceeded = "rate_limit_exceeded";
    public const string ServiceUnavailable = "service_unavailable";
    public const string CapabilityUnsupported = "capability_unsupported";
    public const string HttpsRequired = "https_required";
    public const string TlsVersionUnsupported = "tls_version_unsupported";
    public const string MissingUcpAgent = "missing_ucp_agent";
    public const string InvalidUcpAgent = "invalid_ucp_agent";
    public const string InvalidRequestId = "invalid_request_id";
    public const string AccessDenied = "access_denied";
    public const string NotFound = "not_found";
    public const string BadRequest = "bad_request";
    public const string Unauthorized = "unauthorized";
    public const string InternalError = "internal_error";
}
