namespace Merchello.Core.ApiKeys.Dtos;

public class CreateCommerceApiKeyDto
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public Guid? StoreId { get; set; }
    public List<string> Permissions { get; set; } = [];
    public int? RateLimitPerMinute { get; set; }
    public List<string>? AllowedIpCidrs { get; set; }
    public int? ExpiresInDays { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
}
