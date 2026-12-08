using Merchello.Core.Mcp.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Mcp.Factories;

public class McpOAuthGrantFactory
{
    public McpOAuthGrant Create(CreateMcpOAuthGrantParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var now = DateTime.UtcNow;

        return new McpOAuthGrant
        {
            Id = GuidExtensions.NewSequentialGuid,
            ClientId = parameters.ClientId,
            ClientName = parameters.ClientName,
            UserKey = parameters.UserKey,
            UserName = parameters.UserName,
            ScopesJson = parameters.ScopesJson,
            AccessTokenPrefix = parameters.AccessTokenPrefix,
            AccessTokenHash = parameters.AccessTokenHash,
            AccessTokenExpiresAtUtc = DateTime.SpecifyKind(parameters.AccessTokenExpiresAtUtc, DateTimeKind.Utc),
            RefreshTokenHash = parameters.RefreshTokenHash,
            RefreshTokenExpiresAtUtc = DateTime.SpecifyKind(parameters.RefreshTokenExpiresAtUtc, DateTimeKind.Utc),
            RateLimitPerMinute = Math.Max(1, parameters.RateLimitPerMinute),
            DateCreatedUtc = now,
            DateUpdatedUtc = now
        };
    }
}
