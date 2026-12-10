using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageProductTranslationMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_product_translation";
    public string Description => "Stages a localized product root translation (rootName, rootUrl, pageTitle, metaDescription, description, option/value labels) for an Umbraco culture for human approval in Backoffice.";
    public string RequiredScope => McpScopes.CatalogStage;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];
    public bool IsStageTool => true;
    public string InputSchemaJson => """{"type":"object","required":["productRootId","culture"],"properties":{"productRootId":{"type":"string","format":"uuid"},"culture":{"type":"string","description":"BCP-47 culture code (e.g. 'fr-FR', 'de-DE')."},"rootName":{"type":"string"},"rootUrl":{"type":"string"},"pageTitle":{"type":"string"},"metaDescription":{"type":"string"},"description":{"type":"string"},"optionTranslations":{"type":"array","items":{"type":"object","required":["productOptionId"],"properties":{"productOptionId":{"type":"string","format":"uuid"},"name":{"type":"string"}}}},"optionValueTranslations":{"type":"array","items":{"type":"object","required":["productOptionValueId"],"properties":{"productOptionValueId":{"type":"string","format":"uuid"},"name":{"type":"string"},"fullName":{"type":"string"}}}}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["title", "summary", "oldValue", "newValue"], StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.ProductTranslation, context, arguments, ct);
}
