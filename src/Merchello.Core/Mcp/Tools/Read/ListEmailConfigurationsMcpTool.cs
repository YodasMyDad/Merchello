using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListEmailConfigurationsMcpTool(IEmailConfigurationService emailConfigurationService) : IMcpTool
{
    public string Name => "list_email_configurations";
    public string Description => "Lists automated email notification configurations (topic, template path, subject, recipients, attachments, enabled status).";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"topic":{"type":"string"},"enabled":{"type":"boolean"},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":50,"default":25}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        ["name", "description", "subjectExpression", "toExpression", "fromExpression", "replyToExpression", "ccExpression", "bccExpression"],
        StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var page = await emailConfigurationService.QueryAsync(new EmailConfigurationQueryParameters
        {
            Topic = McpToolJsonHelper.GetOptionalString(arguments, "topic"),
            Enabled = McpToolJsonHelper.GetOptionalBool(arguments, "enabled"),
            Page = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 1000),
            PageSize = McpToolJsonHelper.GetInt(arguments, "pageSize", 25, 1, 50)
        }, ct);

        return McpToolResult.Ok(new
        {
            page = page.PageIndex,
            totalItems = page.TotalItems,
            items = page.Items.Select(e => new
            {
                e.Id,
                e.Name,
                e.Description,
                e.Topic,
                e.Enabled,
                e.TemplatePath,
                e.SubjectExpression,
                e.ToExpression,
                e.CcExpression,
                e.BccExpression,
                e.FromExpression,
                e.ReplyToExpression,
                e.AttachmentAliases,
                e.TotalSent,
                e.TotalFailed,
                e.LastSentUtc
            }).ToList()
        });
    }
}
