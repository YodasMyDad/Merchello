namespace Merchello.Core.Settings.Dtos;

public class StoreConfigurationMcpDto
{
    public bool Enabled { get; set; }

    public bool AllowWriteProposals { get; set; }

    public string? PublicBaseUrl { get; set; }

    public int DailyToolCallQuota { get; set; } = 2000;

    public int DefaultRateLimitPerMinute { get; set; } = 60;

    public List<string> AllowedScopes { get; set; } = [];
}
