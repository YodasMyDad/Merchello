namespace Merchello.Core.ApiKeys.Dtos;

public class UpdateCommerceApiKeyDto
{
    public string? Name { get; set; }
    public string? Description { get; set; }
    public List<string>? Permissions { get; set; }
    public int? RateLimitPerMinute { get; set; }
    public List<string>? AllowedIpCidrs { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public bool ClearExpiration { get; set; }
}
