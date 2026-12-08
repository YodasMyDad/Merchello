using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListEmailTopicsAndTemplatesMcpTool(
    IEmailTopicRegistry topicRegistry,
    IEmailTemplateDiscoveryService templateDiscoveryService) : IMcpTool
{
    public string Name => "list_email_topics_and_templates";
    public string Description => "Lists all registered email trigger topics and discovered Razor/MJML email templates.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var topics = topicRegistry.GetAllTopics().Select(t => new
        {
            t.Topic,
            t.DisplayName,
            t.Category,
            t.Description
        }).ToList();

        var templates = templateDiscoveryService.GetAvailableTemplates().Select(t => new
        {
            t.Path,
            t.DisplayName
        }).ToList();

        return Task.FromResult(McpToolResult.Ok(new { topics, templates }));
    }
}
