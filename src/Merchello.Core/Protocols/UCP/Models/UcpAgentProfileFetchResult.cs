using Microsoft.AspNetCore.Http;

namespace Merchello.Core.Protocols.UCP.Models;

/// <summary>
/// Structured outcome of fetching a UCP platform profile, preserving spec-mandated HTTP status codes.
/// </summary>
public class UcpAgentProfileFetchResult
{
    public bool Success => Profile != null && FailureReason == UcpProfileFetchFailureReason.None;

    public UcpAgentProfile? Profile { get; init; }

    public UcpProfileFetchFailureReason FailureReason { get; init; } = UcpProfileFetchFailureReason.None;

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public int StatusCode { get; init; } = StatusCodes.Status200OK;

    public static UcpAgentProfileFetchResult Ok(UcpAgentProfile profile) => new()
    {
        Profile = profile,
        FailureReason = UcpProfileFetchFailureReason.None,
        StatusCode = StatusCodes.Status200OK
    };

    public static UcpAgentProfileFetchResult InvalidUrl(string message) => new()
    {
        FailureReason = UcpProfileFetchFailureReason.InvalidProfileUrl,
        ErrorCode = ProtocolErrorCodes.InvalidProfileUrl,
        ErrorMessage = message,
        StatusCode = StatusCodes.Status400BadRequest
    };

    public static UcpAgentProfileFetchResult Unreachable(string message) => new()
    {
        FailureReason = UcpProfileFetchFailureReason.ProfileUnreachable,
        ErrorCode = ProtocolErrorCodes.ProfileUnreachable,
        ErrorMessage = message,
        StatusCode = StatusCodes.Status424FailedDependency
    };

    public static UcpAgentProfileFetchResult Malformed(string message) => new()
    {
        FailureReason = UcpProfileFetchFailureReason.ProfileMalformed,
        ErrorCode = ProtocolErrorCodes.ProfileMalformed,
        ErrorMessage = message,
        StatusCode = StatusCodes.Status422UnprocessableEntity
    };
}
