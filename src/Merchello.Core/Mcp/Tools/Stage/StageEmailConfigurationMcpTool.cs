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
        "Stages creation or update of an automated transactional email configuration for a registered topic and template for human review in Backoffice.";

    public string RequiredScope => McpScopes.SetupStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","required":["name","topic","templatePath","toExpression","subjectExpression"],"properties":{"id":{"type":"string","description":"Optional existing email configuration ID to update."},"name":{"type":"string"},"topic":{"type":"string","description":"Registered email topic (call list_email_topics_and_templates to discover)."},"templatePath":{"type":"string","description":"Relative Razor template path (e.g. OrderConfirmation.cshtml)."},"toExpression":{"type":"string"},"subjectExpression":{"type":"string"},"enabled":{"type":"boolean","default":true},"ccExpression":{"type":"string"},"bccExpression":{"type":"string"},"fromExpression":{"type":"string"},"replyToExpression":{"type":"string"},"description":{"type":"string"},"attachmentAliases":{"type":"array","items":{"type":"string"}}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.EmailConfiguration, context, arguments, ct);
}
