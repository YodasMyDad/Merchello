using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageDiscountMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_discount";

    public string Description =>
        "Stages creation or update of a percentage, fixed-amount, free-shipping, or Buy X Get Y discount (code or automatic) with dry-run validation for human review in Backoffice. When updating, fields you leave out stay as they are and null clears a value. The reviewer sees every changed field.";

    public string RequiredScope => McpScopes.DiscountsStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Discounts.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","properties":{"id":{"type":"string","description":"Existing discount ID to update. Without it, name, category and method are required."},"name":{"type":"string"},"description":{"type":["string","null"]},"category":{"type":"string","enum":["AmountOffOrder","AmountOffProducts","FreeShipping","BuyXGetY"]},"method":{"type":"string","enum":["Code","Automatic"]},"code":{"type":"string","description":"Only with method Code."},"valueType":{"type":"string","enum":["Percentage","FixedAmount","Free"],"description":"Default when creating: Percentage."},"value":{"type":"number","minimum":0},"startsAt":{"type":"string","format":"date-time"},"endsAt":{"type":["string","null"],"format":"date-time"},"totalUsageLimit":{"type":["integer","null"],"minimum":1},"perCustomerUsageLimit":{"type":["integer","null"],"minimum":1},"perOrderUsageLimit":{"type":["integer","null"],"minimum":1},"requirementType":{"type":"string","enum":["None","MinimumPurchaseAmount","MinimumQuantity"],"description":"Default when creating: None."},"requirementValue":{"type":"number","minimum":0,"description":"Needs a requirementType other than None."},"canCombineWithProductDiscounts":{"type":"boolean","description":"Default when creating: false."},"canCombineWithOrderDiscounts":{"type":"boolean","description":"Default when creating: false."},"canCombineWithShippingDiscounts":{"type":"boolean","description":"Default when creating: false."},"applyAfterTax":{"type":"boolean","description":"Default when creating: false."},"priority":{"type":"integer","description":"Default when creating: 1000."},"targetRules":{"type":"array","items":{"type":"object"}},"buyXGetYConfig":{"type":"object"},"freeShippingConfig":{"type":"object"}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys => McpStageToolHelper.UntrustedOutputKeys;

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.Discount, context, arguments, ct);
}
