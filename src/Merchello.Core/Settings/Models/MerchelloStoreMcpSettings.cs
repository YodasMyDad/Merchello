namespace Merchello.Core.Settings.Models;

/// <summary>
/// Backoffice-managed MCP server settings stored in the database on <see cref="MerchelloStore"/>.
/// Defaults keep MCP strictly off until explicitly enabled by a store administrator.
/// </summary>
public class MerchelloStoreMcpSettings
{
    public bool Enabled { get; set; }

    public bool AllowWriteProposals { get; set; }

    /// <summary>
    /// Optional public base URL override for MCP OAuth discovery and Backoffice review links.
    /// Falls back to Ucp.PublicBaseUrl, StoreWebsiteUrl, or request origin when null.
    /// </summary>
    public string? PublicBaseUrl { get; set; }

    public int DailyToolCallQuota { get; set; } = 2000;

    public int DefaultRateLimitPerMinute { get; set; } = 60;

    /// <summary>
    /// Optional allow-list of MCP scopes. Empty list permits all supported scopes.
    /// </summary>
    public List<string> AllowedScopes { get; set; } = [];
}
