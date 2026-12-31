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
        "Stages creation or update of a rule-based upsell recommendation (trigger rules, recommended products/collections, display locations, checkout mode) for human review in Backoffice. When updating, fields you leave out stay as they are and null clears a value. The reviewer sees every changed field.";

    public string RequiredScope => McpScopes.DiscountsStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Discounts.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","properties":{"id":{"type":"string","description":"Existing upsell rule ID to update. Without it, name and heading are required."},"name":{"type":"string"},"heading":{"type":"string"},"description":{"type":["string","null"]},"message":{"type":["string","null"]},"priority":{"type":"integer","description":"Default when creating: 1000."},"maxProducts":{"type":"integer","minimum":1,"maximum":20,"description":"Default when creating: 4."},"sortBy":{"type":"string","enum":["BestSeller","PriceLowToHigh","PriceHighToLow","Name","DateAdded","Random"],"description":"Default when creating: BestSeller."},"suppressIfInCart":{"type":"boolean","description":"Default when creating: true."},"displayLocation":{"type":"integer","description":"Bitmask: 1=Checkout, 2=Basket, 4=ProductPage, 8=Email, 16=Confirmation, 31=All. Default when creating: 31."},"checkoutMode":{"type":"string","enum":["Inline","Interstitial","OrderBump","PostPurchase"],"description":"Default when creating: Inline."},"defaultChecked":{"type":"boolean","description":"Default when creating: false."},"autoAddToBasket":{"type":"boolean","description":"Default when creating: false."},"startsAt":{"type":"string","format":"date-time"},"endsAt":{"type":["string","null"],"format":"date-time"},"triggerRules":{"type":"array","items":{"type":"object"}},"recommendationRules":{"type":"array","items":{"type":"object"}}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys => McpStageToolHelper.UntrustedOutputKeys;

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.UpsellRule, context, arguments, ct);
}
