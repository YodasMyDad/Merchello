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
        "Stages creation or update of a percentage, fixed-amount, free-shipping, or Buy X Get Y discount (code or automatic) with dry-run validation for human review in Backoffice.";

    public string RequiredScope => McpScopes.DiscountsStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Discounts.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","required":["name","category","method"],"properties":{"id":{"type":"string"},"name":{"type":"string"},"description":{"type":"string"},"category":{"type":"string","enum":["AmountOffOrder","AmountOffProducts","FreeShipping","BuyXGetY"]},"method":{"type":"string","enum":["Code","Automatic"]},"code":{"type":"string"},"valueType":{"type":"string","enum":["Percentage","FixedAmount","Free"],"default":"Percentage"},"value":{"type":"number","minimum":0},"startsAt":{"type":"string","format":"date-time"},"endsAt":{"type":"string","format":"date-time"},"totalUsageLimit":{"type":"integer","minimum":1},"perCustomerUsageLimit":{"type":"integer","minimum":1},"perOrderUsageLimit":{"type":"integer","minimum":1},"requirementType":{"type":"string","enum":["None","MinimumPurchaseAmount","MinimumQuantity"],"default":"None"},"requirementValue":{"type":"number","minimum":0},"canCombineWithProductDiscounts":{"type":"boolean","default":false},"canCombineWithOrderDiscounts":{"type":"boolean","default":false},"canCombineWithShippingDiscounts":{"type":"boolean","default":false},"applyAfterTax":{"type":"boolean","default":false},"priority":{"type":"integer","default":1000},"targetRules":{"type":"array","items":{"type":"object"}},"buyXGetYConfig":{"type":"object"},"freeShippingConfig":{"type":"object"}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.Discount, context, arguments, ct);
}
