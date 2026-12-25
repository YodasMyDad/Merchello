using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageManagePriceListMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_manage_price_list";
    public string Description => "Stages creating or updating a fixed multi-currency/member-tier Price List and/or upserting up to 100 variant price entries for human approval in Backoffice. When updating, fields you leave out stay as they are and null clears a value. The reviewer sees every changed field.";
    public string RequiredScope => McpScopes.CatalogStage;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];
    public bool IsStageTool => true;
    public string InputSchemaJson => """{"type":"object","properties":{"id":{"type":"string","format":"uuid","description":"Omit to create a new price list, or provide UUID to update."},"name":{"type":"string"},"alias":{"type":"string","description":"Only for a new price list."},"currencyCode":{"type":"string","minLength":3,"maxLength":3},"pricesIncludeTax":{"type":["boolean","null"]},"priority":{"type":"integer","description":"Default when creating: 1000."},"isActive":{"type":"boolean","description":"Default when creating: true."},"startsAtUtc":{"type":["string","null"],"format":"date-time"},"endsAtUtc":{"type":["string","null"],"format":"date-time"},"assignments":{"type":"array","items":{"type":"object","properties":{"assignmentType":{"type":"string","enum":["Market","CustomerSegment","MemberGroup"]},"marketId":{"type":"string","format":"uuid"},"customerSegmentId":{"type":"string","format":"uuid"},"memberGroupKey":{"type":"string","format":"uuid"},"memberGroupName":{"type":"string"}}},"description":"The complete list of assignments. It replaces the current one."},"entries":{"type":"array","maxItems":100,"items":{"type":"object","required":["productId","price"],"properties":{"productId":{"type":"string","format":"uuid"},"currencyCode":{"type":"string"},"price":{"type":"number","minimum":0},"compareAtPrice":{"type":["number","null"],"minimum":0},"minQuantity":{"type":"integer","minimum":1,"description":"Default when creating: 1."},"pricesIncludeTax":{"type":["boolean","null"]}}},"description":"Prices to add or change. Entries you do not list stay as they are."}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys => McpStageToolHelper.UntrustedOutputKeys;

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.ManagePriceList, context, arguments, ct);
}
