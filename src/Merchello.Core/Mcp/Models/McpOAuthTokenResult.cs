using Merchello.Core.Mcp.Dtos;

namespace Merchello.Core.Mcp.Models;

public sealed class McpOAuthTokenResult
{
    public bool Success { get; init; }

    public int StatusCode { get; init; } = 200;

    public McpOAuthTokenResponseDto? Response { get; init; }

    public string? Error { get; init; }

    public string? ErrorDescription { get; init; }

    public static McpOAuthTokenResult Ok(McpOAuthTokenResponseDto response) => new()
    {
        Success = true,
        StatusCode = 200,
        Response = response
    };

    public static McpOAuthTokenResult Fail(string error, string description, int statusCode = 400) => new()
    {
        Success = false,
        StatusCode = statusCode,
        Error = error,
        ErrorDescription = description
    };
}
