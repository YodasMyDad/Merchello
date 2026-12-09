using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageManageMarketMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_manage_market";
    public string Description => "Stages creating or updating a regional sales Market (currency, country codes, culture, gross-tax override, percentage adjustment, and rounding rule) for human approval in Backoffice.";
    public string RequiredScope => McpScopes.SetupStage;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];
    public bool IsStageTool => true;
    public string InputSchemaJson => """{"type":"object","required":["name","currencyCode"],"properties":{"id":{"type":"string","format":"uuid","description":"Omit to create a new market, or provide UUID to update."},"name":{"type":"string"},"alias":{"type":"string"},"currencyCode":{"type":"string","minLength":3,"maxLength":3},"defaultCulture":{"type":"string"},"pricesIncludeTax":{"type":"boolean"},"shippingPricesIncludeTax":{"type":"boolean"},"percentageAdjustment":{"type":"number","default":0},"roundingRule":{"type":"string","enum":["None","NearestWhole","Dot99","Dot95"],"default":"None"},"isDefault":{"type":"boolean","default":false},"isActive":{"type":"boolean","default":true},"sortOrder":{"type":"integer","default":0},"countryCodes":{"type":"array","items":{"type":"string"}}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["title", "summary", "oldValue", "newValue"], StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.ManageMarket, context, arguments, ct);
}
