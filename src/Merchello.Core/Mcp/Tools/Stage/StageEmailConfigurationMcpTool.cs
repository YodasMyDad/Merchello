using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageEmailConfigurationMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_email_configuration";

    public string Description =>
        "Stages creation or update of an automated transactional email configuration for a registered topic and template for human review in Backoffice. When updating, fields you leave out stay as they are and null clears a value. The reviewer sees every changed field.";

    public string RequiredScope => McpScopes.SetupStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","properties":{"id":{"type":"string","description":"Existing email configuration ID to update. Without it, name, topic, templatePath, toExpression and subjectExpression are required."},"name":{"type":"string"},"topic":{"type":"string","description":"Registered email topic (call list_email_topics_and_templates to discover)."},"templatePath":{"type":"string","description":"Relative Razor template path (e.g. OrderConfirmation.cshtml)."},"toExpression":{"type":"string"},"subjectExpression":{"type":"string"},"enabled":{"type":"boolean","description":"Default when creating: true."},"ccExpression":{"type":["string","null"]},"bccExpression":{"type":["string","null"]},"fromExpression":{"type":["string","null"]},"replyToExpression":{"type":["string","null"]},"description":{"type":["string","null"]},"attachmentAliases":{"type":"array","items":{"type":"string"}}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys => McpStageToolHelper.UntrustedOutputKeys;

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.EmailConfiguration, context, arguments, ct);
}
