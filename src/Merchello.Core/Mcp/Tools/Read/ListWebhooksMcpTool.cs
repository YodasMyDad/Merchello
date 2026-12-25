using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListWebhooksMcpTool(IWebhookService webhookService) : IMcpTool
{
    public string Name => "list_webhooks";
    public string Description => "Lists outbound webhook subscriptions with signing secrets strictly masked.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"topic":{"type":"string"},"isActive":{"type":"boolean"},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":50,"default":25}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "targetUrl"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var page = await webhookService.QuerySubscriptionsAsync(new WebhookSubscriptionQueryParameters
        {
            Topic = McpToolJsonHelper.GetOptionalString(arguments, "topic"),
            IsActive = McpToolJsonHelper.GetOptionalBool(arguments, "isActive"),
            Page = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 1000),
            PageSize = McpToolJsonHelper.GetInt(arguments, "pageSize", 25, 1, 50)
        }, ct);

        return McpToolResult.Ok(new
        {
            page = page.PageIndex,
            totalItems = page.TotalItems,
            items = page.Items.Select(w => new
            {
                w.Id,
                w.Name,
                w.Topic,
                w.TargetUrl,
                w.IsActive,
                authType = w.AuthType.ToString(),
                hasSecret = !string.IsNullOrWhiteSpace(w.Secret),
                secret = !string.IsNullOrWhiteSpace(w.Secret) ? "********" : null,
                w.SuccessCount,
                w.FailureCount,
                w.LastTriggeredUtc
            }).ToList()
        });
    }
}
