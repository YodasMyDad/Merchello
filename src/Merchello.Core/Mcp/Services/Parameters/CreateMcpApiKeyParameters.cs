using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Mcp.Services.Parameters;

public class CreateMcpApiKeyParameters
{
    public required string Name { get; init; }

    public required IReadOnlyList<string> Scopes { get; init; }

    public int? RateLimitPerMinute { get; init; }

    public int? ExpiresInDays { get; init; }

    public required IUser AuthorizingUser { get; init; }
}
