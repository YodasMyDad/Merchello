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
    public string Description => "Stages creating or updating a regional sales Market (currency, country codes, culture, gross-tax override, percentage adjustment, and rounding rule) for human approval in Backoffice. When updating, fields you leave out stay as they are and null clears a value. The reviewer sees every changed field.";
    public string RequiredScope => McpScopes.SetupStage;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write, MerchelloPermissions.Catalog.Write];
    public bool IsStageTool => true;
    public string InputSchemaJson => """{"type":"object","properties":{"id":{"type":"string","format":"uuid","description":"Omit to create a new market, or provide UUID to update."},"name":{"type":"string"},"alias":{"type":"string","description":"Only for a new market."},"currencyCode":{"type":"string","minLength":3,"maxLength":3},"defaultCulture":{"type":["string","null"]},"pricesIncludeTax":{"type":["boolean","null"]},"shippingPricesIncludeTax":{"type":["boolean","null"]},"percentageAdjustment":{"type":"number","description":"Default when creating: 0."},"roundingRule":{"type":"string","enum":["None","NearestWhole","Dot99","Dot95"],"description":"Default when creating: None."},"isDefault":{"type":"boolean","description":"Default when creating: false."},"isActive":{"type":"boolean","description":"Default when creating: true."},"sortOrder":{"type":"integer","description":"Default when creating: 0."},"countryCodes":{"type":"array","items":{"type":"string","minLength":2,"maxLength":2}}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys => McpStageToolHelper.UntrustedOutputKeys;

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.ManageMarket, context, arguments, ct);
}
