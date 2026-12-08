namespace Merchello.Core.Mcp.Models;

public enum McpAuthStatus
{
    Succeeded = 0,
    Disabled = 1,
    MissingOrInvalidToken = 2,
    UserUnavailable = 3,
    RateLimited = 4
}
