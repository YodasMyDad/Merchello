namespace Merchello.Core.Protocols;

/// <summary>
/// Standard response from protocol adapter operations.
/// </summary>
public class ProtocolResponse
{
    public required bool Success { get; init; }
    public required int StatusCode { get; init; }
    public object? Data { get; init; }
    public ProtocolError? Error { get; init; }

    public static ProtocolResponse Ok(object data) => new()
    {
        Success = true,
        StatusCode = 200,
        Data = data
    };

    public static ProtocolResponse Created(object data) => new()
    {
        Success = true,
        StatusCode = 201,
        Data = data
    };

    public static ProtocolResponse NotFound(string message, string? code = null) => new()
    {
        Success = false,
        StatusCode = 404,
        Error = new ProtocolError { Code = code ?? ProtocolErrorCodes.NotFound, Message = message }
    };

    public static ProtocolResponse BadRequest(string message, string? code = null, string? continueUrl = null) => new()
    {
        Success = false,
        StatusCode = 400,
        Error = new ProtocolError { Code = code ?? ProtocolErrorCodes.BadRequest, Message = message, ContinueUrl = continueUrl }
    };

    public static ProtocolResponse Unauthorized(string message, string? code = null) => new()
    {
        Success = false,
        StatusCode = 401,
        Error = new ProtocolError { Code = code ?? ProtocolErrorCodes.Unauthorized, Message = message }
    };

    public static ProtocolResponse Forbidden(string message, string? code = null) => new()
    {
        Success = false,
        StatusCode = 403,
        Error = new ProtocolError { Code = code ?? ProtocolErrorCodes.ProfileNotTrusted, Message = message }
    };

    public static ProtocolResponse Conflict(string message, string? code = null) => new()
    {
        Success = false,
        StatusCode = 409,
        Error = new ProtocolError { Code = code ?? ProtocolErrorCodes.IdempotencyConflict, Message = message }
    };

    public static ProtocolResponse UnprocessableEntity(string message, string? code = null, string? continueUrl = null) => new()
    {
        Success = false,
        StatusCode = 422,
        Error = new ProtocolError { Code = code ?? ProtocolErrorCodes.ProfileMalformed, Message = message, ContinueUrl = continueUrl }
    };

    public static ProtocolResponse FailedDependency(string message, string? code = null) => new()
    {
        Success = false,
        StatusCode = 424,
        Error = new ProtocolError { Code = code ?? ProtocolErrorCodes.ProfileUnreachable, Message = message }
    };

    public static ProtocolResponse ServiceUnavailable(string message, string? code = null) => new()
    {
        Success = false,
        StatusCode = 503,
        Error = new ProtocolError { Code = code ?? ProtocolErrorCodes.ServiceUnavailable, Message = message }
    };

    public static ProtocolResponse InternalError(string message) => new()
    {
        Success = false,
        StatusCode = 500,
        Error = new ProtocolError { Code = ProtocolErrorCodes.InternalError, Message = message }
    };

    /// <summary>
    /// Returns HTTP 422 version_unsupported error per UCP v2026-08-25 overview specification.
    /// </summary>
    public static ProtocolResponse VersionUnsupported(string requestedVersion, string supportedVersion, string? continueUrl = null) => new()
    {
        Success = false,
        StatusCode = 422,
        Error = new ProtocolError
        {
            Code = ProtocolErrorCodes.VersionUnsupported,
            Message = $"Protocol version '{requestedVersion}' is not supported. Supported version: '{supportedVersion}'.",
            ContinueUrl = continueUrl
        }
    };
}
