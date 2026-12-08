using Merchello.Core.Mcp.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Mcp.Factories;

public class McpApiKeyFactory
{
    public McpApiKey Create(CreateMcpApiKeyEntityParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        return new McpApiKey
        {
            Id = GuidExtensions.NewSequentialGuid,
            Name = parameters.Name,
            KeyPrefix = parameters.KeyPrefix,
            KeyHash = parameters.KeyHash,
            UserKey = parameters.UserKey,
            UserName = parameters.UserName,
            ScopesJson = parameters.ScopesJson,
            RateLimitPerMinute = Math.Max(1, parameters.RateLimitPerMinute),
            ExpiresAtUtc = parameters.ExpiresAtUtc.HasValue
                ? DateTime.SpecifyKind(parameters.ExpiresAtUtc.Value, DateTimeKind.Utc)
                : null,
            DateCreatedUtc = DateTime.UtcNow
        };
    }
}
