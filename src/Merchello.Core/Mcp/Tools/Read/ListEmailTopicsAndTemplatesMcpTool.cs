using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListEmailTopicsAndTemplatesMcpTool(
    IEmailTopicRegistry topicRegistry,
    IEmailTemplateDiscoveryService templateDiscoveryService,
    IEmailTokenResolver? tokenResolver = null,
    IEmailAttachmentResolver? attachmentResolver = null) : IMcpTool
{
    public string Name => "list_email_topics_and_templates";
    public string Description => "Lists all registered email trigger topics (with available tokens and attachment aliases) and discovered built-in/custom Razor/MJML email templates.";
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
            t.Description,
            availableTokens = tokenResolver?.GetAvailableTokens(t.Topic)
                .Select(tok => new { tok.Path, tok.DisplayName, tok.DataType })
                .ToList() ?? [],
            availableAttachments = attachmentResolver?.GetAttachmentsForTopic(t.Topic)
                .Select(a => new { a.Alias, a.DisplayName, a.Description })
                .ToList() ?? []
        }).ToList();

        var templates = templateDiscoveryService.GetAvailableTemplates().Select(t => new
        {
            t.Path,
            t.DisplayName,
            t.Source,
            t.IsHostOverride,
            t.ModelTypeName,
            t.CompatibleTopics
        }).ToList();

        return Task.FromResult(McpToolResult.Ok(new { topics, templates }));
    }
}
