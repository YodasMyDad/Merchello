namespace Merchello.Core.ApiKeys.Factories;

public class CreateCommerceApiKeyEntityParameters
{
    public Guid? StoreId { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required string KeyPrefix { get; init; }
    public required string KeySalt { get; init; }
    public required string KeyHash { get; init; }
    public required string PermissionsJson { get; init; }
    public int RateLimitPerMinute { get; init; } = 120;
    public string? AllowedIpCidrsJson { get; init; }
    public DateTime? ExpiresAtUtc { get; init; }
    public Guid? CreatedByUserKey { get; init; }
    public string? CreatedByUserName { get; init; }
}
