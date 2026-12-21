using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.ApiKeys.Services.Parameters;

public class UpdateCommerceApiKeyParameters
{
    public required Guid Id { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public IReadOnlyCollection<string>? Permissions { get; init; }
    public int? RateLimitPerMinute { get; init; }
    public IReadOnlyCollection<string>? AllowedIpCidrs { get; init; }
    public DateTime? ExpiresAtUtc { get; init; }
    public bool ClearExpiration { get; init; }
    public required IUser AuthorizingUser { get; init; }
}
