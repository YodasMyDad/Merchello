using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageUpsellRuleMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_upsell_rule";

    public string Description =>
        "Stages creation or update of a rule-based upsell recommendation (trigger rules, recommended products/collections, display locations, checkout mode) for human review in Backoffice.";

    public string RequiredScope => McpScopes.DiscountsStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Discounts.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","required":["name","heading"],"properties":{"id":{"type":"string"},"name":{"type":"string"},"heading":{"type":"string"},"description":{"type":"string"},"message":{"type":"string"},"priority":{"type":"integer","default":1000},"maxProducts":{"type":"integer","minimum":1,"maximum":20,"default":4},"sortBy":{"type":"string","enum":["BestSeller","PriceLowToHigh","PriceHighToLow","Name","DateAdded","Random"],"default":"BestSeller"},"suppressIfInCart":{"type":"boolean","default":true},"displayLocation":{"type":"integer","description":"Bitmask: 1=Checkout, 2=Basket, 4=ProductPage, 8=Email, 16=Confirmation, 31=All.","default":31},"checkoutMode":{"type":"string","enum":["Inline","Interstitial","OrderBump","PostPurchase"],"default":"Inline"},"defaultChecked":{"type":"boolean","default":false},"autoAddToBasket":{"type":"boolean","default":false},"startsAt":{"type":"string","format":"date-time"},"endsAt":{"type":"string","format":"date-time"},"triggerRules":{"type":"array","items":{"type":"object"}},"recommendationRules":{"type":"array","items":{"type":"object"}}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.UpsellRule, context, arguments, ct);
}
