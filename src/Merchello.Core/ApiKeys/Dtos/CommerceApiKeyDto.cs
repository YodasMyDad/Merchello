namespace Merchello.Core.ApiKeys.Dtos;

public class CommerceApiKeyDto
{
    public Guid Id { get; set; }
    public Guid? StoreId { get; set; }
    public string? StoreName { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string KeyPrefix { get; set; } = string.Empty;
    public List<string> Permissions { get; set; } = [];
    public int RateLimitPerMinute { get; set; }
    public List<string> AllowedIpCidrs { get; set; } = [];
    public DateTime? ExpiresAtUtc { get; set; }
    public DateTime? LastUsedAtUtc { get; set; }
    public bool IsRevoked { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public string? RevokedByUserName { get; set; }
    public string? CreatedByUserName { get; set; }
    public bool IsActive { get; set; }
    public bool IsExpired { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public DateTime DateCreatedUtc { get; set; }
    public DateTime DateUpdatedUtc { get; set; }
}
