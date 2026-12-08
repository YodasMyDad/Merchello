namespace Merchello.Core.Mcp.Dtos;

public class McpOverviewDto
{
    public bool HostAllowEnable { get; set; }

    public bool StoreEnabled { get; set; }

    public bool EffectiveEnabled { get; set; }

    public bool AllowWriteProposals { get; set; }

    public string McpEndpointUrl { get; set; } = string.Empty;

    public string OAuthIssuerUrl { get; set; } = string.Empty;

    public string ProtectedResourceMetadataUrl { get; set; } = string.Empty;

    public int DailyToolCallQuota { get; set; }

    public int DefaultRateLimitPerMinute { get; set; }

    public List<string> AllowedScopes { get; set; } = [];

    public int ConnectedGrantsCount { get; set; }

    public int ActiveApiKeysCount { get; set; }

    public int PendingProposalsCount { get; set; }

    public List<McpScopeInfoDto> SupportedScopes { get; set; } = [];

    public McpQuickConnectSnippetsDto QuickConnectSnippets { get; set; } = new();
}
