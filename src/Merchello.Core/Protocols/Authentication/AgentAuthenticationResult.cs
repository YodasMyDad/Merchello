namespace Merchello.Core.Protocols.Authentication;

/// <summary>
/// Result of authenticating an external agent.
/// </summary>
public class AgentAuthenticationResult
{
    public required bool IsAuthenticated { get; init; }
    public AgentIdentity? Identity { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ErrorCode { get; init; }
    public int StatusCode { get; init; } = 401;

    public static AgentAuthenticationResult Success(AgentIdentity identity) => new()
    {
        IsAuthenticated = true,
        Identity = identity,
        StatusCode = 200
    };

    public static AgentAuthenticationResult Failure(string message, string? code = null, int statusCode = 401) => new()
    {
        IsAuthenticated = false,
        ErrorMessage = message,
        ErrorCode = code,
        StatusCode = statusCode
    };

    public static AgentAuthenticationResult Anonymous() => new()
    {
        IsAuthenticated = false,
        StatusCode = 401
    };
}
