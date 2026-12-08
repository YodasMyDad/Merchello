namespace Merchello.Core.Mcp.Models;

public sealed class McpAuthenticationOutcome
{
    public required McpAuthStatus Status { get; init; }

    public AuthenticatedMcpContext? Context { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorDescription { get; init; }

    public int? RateLimitLimit { get; init; }

    public int? RateLimitRemaining { get; init; }

    public long? RateLimitResetUnixSeconds { get; init; }

    public int? RetryAfterSeconds { get; init; }

    public bool IsAuthenticated => Status == McpAuthStatus.Succeeded && Context != null;

    public static McpAuthenticationOutcome Succeeded(AuthenticatedMcpContext context) => new()
    {
        Status = McpAuthStatus.Succeeded,
        Context = context,
        RateLimitLimit = context.RateLimitLimit,
        RateLimitRemaining = context.RateLimitRemaining,
        RateLimitResetUnixSeconds = context.RateLimitResetUnixSeconds
    };

    public static McpAuthenticationOutcome Disabled() => new()
    {
        Status = McpAuthStatus.Disabled,
        ErrorCode = "mcp_disabled",
        ErrorDescription = "MCP server is disabled."
    };

    public static McpAuthenticationOutcome Unauthorized(string errorCode, string description) => new()
    {
        Status = McpAuthStatus.MissingOrInvalidToken,
        ErrorCode = errorCode,
        ErrorDescription = description
    };

    public static McpAuthenticationOutcome UserUnavailable(string description) => new()
    {
        Status = McpAuthStatus.UserUnavailable,
        ErrorCode = "invalid_token",
        ErrorDescription = description
    };

    public static McpAuthenticationOutcome RateLimited(int limit, long resetUnixSeconds, int retryAfterSeconds) => new()
    {
        Status = McpAuthStatus.RateLimited,
        ErrorCode = "rate_limit_exceeded",
        ErrorDescription = "Rate limit exceeded for this MCP credential.",
        RateLimitLimit = limit,
        RateLimitRemaining = 0,
        RateLimitResetUnixSeconds = resetUnixSeconds,
        RetryAfterSeconds = Math.Max(1, retryAfterSeconds)
    };
}
