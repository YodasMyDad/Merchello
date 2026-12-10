using System.Text.Json;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Services;

public class McpOverviewService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloStoreSettingsService storeSettingsService,
    IMerchelloPermissionEvaluator permissionEvaluator,
    IOptionsMonitor<McpOptions> mcpOptions,
    IStoreContext? storeContext = null) : IMcpOverviewService
{
    private static readonly JsonSerializerOptions PrettyJsonOptions = new() { WriteIndented = true };

    public async Task<McpOverviewDto> GetOverviewAsync(
        IUser? currentUser,
        string? requestScheme,
        string? requestHost,
        string? requestPathBase,
        CancellationToken ct = default)
    {
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var hostAllowEnable = mcpOptions.CurrentValue.AllowEnable;
        var storeMcp = runtimeSettings.Mcp;
        var effectiveEnabled = hostAllowEnable && storeMcp.Enabled;

        var baseUrl = McpUrlHelper.ResolveBaseUrl(runtimeSettings, requestScheme, requestHost, requestPathBase);
        var mcpEndpointUrl = $"{baseUrl}{McpUrlHelper.McpEndpointPath}";
        var oauthIssuerUrl = $"{baseUrl}{McpUrlHelper.OAuthIssuerPath}";
        var protectedResourceUrl = $"{baseUrl}{McpUrlHelper.ProtectedResourceMetadataPath}";

        var now = DateTime.UtcNow;
        int connectedGrantsCount;
        int activeApiKeysCount;
        int pendingProposalsCount;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (connectedGrantsCount, activeApiKeysCount, pendingProposalsCount) = await scope.ExecuteWithContextAsync(async db =>
            {
                var grants = await db.McpOAuthGrants
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, g => g.StoreId)
                    .CountAsync(g => g.RevokedAtUtc == null && g.RefreshTokenExpiresAtUtc > now, ct);
                var keys = await db.McpApiKeys
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, k => k.StoreId)
                    .CountAsync(k => k.RevokedAtUtc == null && (k.ExpiresAtUtc == null || k.ExpiresAtUtc > now), ct);
                var proposals = await db.McpActionProposals
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, p => p.StoreId)
                    .CountAsync(p => p.Status == McpProposalStatus.Pending && p.ExpiresAtUtc > now, ct);
                return (grants, keys, proposals);
            });
            scope.Complete();
        }

        var hasSection = permissionEvaluator.HasSectionAccess(currentUser);
        var livePermissions = permissionEvaluator.GetEffectivePermissions(currentUser);

        var supportedScopes = McpScopes.All
            .Select(def => new McpScopeInfoDto
            {
                Name = def.Name,
                Description = def.Description,
                IsWriteScope = def.IsWriteScope,
                RequiredPermissions = [.. def.RequiredPermissions],
                UserCanGrant = McpScopes.CanUserHoldScope(def.Name, hasSection, livePermissions)
            })
            .ToList();

        var nonDefaultStoreKey = storeContext is { IsDefaultStore: false } &&
            !string.IsNullOrWhiteSpace(storeContext.CurrentStoreKey)
            ? storeContext.CurrentStoreKey.Trim()
            : null;

        var httpHeaders = new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer mch_live_YOUR_API_KEY"
        };
        if (nonDefaultStoreKey != null)
        {
            httpHeaders["X-Merchello-Store"] = nonDefaultStoreKey;
        }

        var claudeDesktopArgs = nonDefaultStoreKey != null
            ? new[] { "-y", "mcp-remote", mcpEndpointUrl, "--header", $"X-Merchello-Store:{nonDefaultStoreKey}" }
            : new[] { "-y", "mcp-remote", mcpEndpointUrl };

        var claudeCodeCommand = nonDefaultStoreKey != null
            ? $"claude mcp add --transport http merchello {mcpEndpointUrl} --header \"Authorization: Bearer mch_live_YOUR_API_KEY\" --header \"X-Merchello-Store: {nonDefaultStoreKey}\""
            : $"claude mcp add --transport http merchello {mcpEndpointUrl} --header \"Authorization: Bearer mch_live_YOUR_API_KEY\"";

        var claudeDesktopJson = JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["merchello"] = new
                {
                    command = "npx",
                    args = claudeDesktopArgs
                }
            }
        }, PrettyJsonOptions);

        var cursorJson = JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["merchello"] = new
                {
                    url = mcpEndpointUrl,
                    headers = httpHeaders
                }
            }
        }, PrettyJsonOptions);

        var vsCodeJson = JsonSerializer.Serialize(new
        {
            servers = new Dictionary<string, object>
            {
                ["merchello"] = new
                {
                    type = "http",
                    url = mcpEndpointUrl,
                    headers = httpHeaders
                }
            }
        }, PrettyJsonOptions);

        var pairedUmbracoMcpJson = JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["umbraco-dev"] = new
                {
                    command = "npx",
                    args = new[] { "-y", "@umbraco-cms/mcp-dev" },
                    env = new Dictionary<string, string>
                    {
                        ["UMBRACO_BASE_URL"] = baseUrl,
                        ["UMBRACO_CLIENT_ID"] = "umbraco-back-office-mcp",
                        ["UMBRACO_CLIENT_SECRET"] = "YOUR_UMBRACO_API_USER_SECRET",
                        ["UMBRACO_INCLUDE_TOOL_COLLECTIONS"] = "document,document-type,data-type,media"
                    }
                },
                ["merchello"] = new
                {
                    url = $"{mcpEndpointUrl}?modes=onboarding,catalog",
                    headers = httpHeaders
                }
            }
        }, PrettyJsonOptions);

        return new McpOverviewDto
        {
            HostAllowEnable = hostAllowEnable,
            StoreEnabled = storeMcp.Enabled,
            EffectiveEnabled = effectiveEnabled,
            AllowWriteProposals = effectiveEnabled && storeMcp.AllowWriteProposals,
            McpEndpointUrl = mcpEndpointUrl,
            OAuthIssuerUrl = oauthIssuerUrl,
            ProtectedResourceMetadataUrl = protectedResourceUrl,
            DailyToolCallQuota = storeMcp.DailyToolCallQuota,
            DefaultRateLimitPerMinute = storeMcp.DefaultRateLimitPerMinute,
            AllowedScopes = [.. storeMcp.AllowedScopes],
            ConnectedGrantsCount = connectedGrantsCount,
            ActiveApiKeysCount = activeApiKeysCount,
            PendingProposalsCount = pendingProposalsCount,
            SupportedScopes = supportedScopes,
            QuickConnectSnippets = new McpQuickConnectSnippetsDto
            {
                McpServerUrl = mcpEndpointUrl,
                ClaudeDesktopJson = claudeDesktopJson,
                CursorJson = cursorJson,
                VsCodeJson = vsCodeJson,
                ClaudeCodeCommand = claudeCodeCommand,
                PairedUmbracoMcpJson = pairedUmbracoMcpJson,
                FilteringHint = $"Keep LLM context windows small using query parameters or X-Merchello-Mcp-* headers:\n  • Workflow modes: {mcpEndpointUrl}?modes=catalog,localization (onboarding | catalog | operations | marketing | localization | devops | readonly)\n  • Specific collections: {mcpEndpointUrl}?collections=orders,draft-orders,subscriptions,gift-cards\n  • Read-only mode: {mcpEndpointUrl}?readonly=true  (or ?slices=read,list,search)\n  • Multi-store targeting: credentials are pinned to their issuing store; to target another store, use a credential minted for that store together with header X-Merchello-Store: <storeKey>",
                LocalhostTunnelHint = "For cloud Claude.ai or ChatGPT to reach localhost during development, expose your site over HTTPS using Visual Studio Dev Tunnels (`devtunnel host -p 44300 --allow-anonymous`) or Cloudflare Tunnel (`cloudflared tunnel --url https://localhost:44300`), then set the tunnel origin as your MCP Public Base URL."
            }
        };
    }
}
