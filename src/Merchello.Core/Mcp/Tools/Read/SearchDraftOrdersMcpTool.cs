using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class SearchDraftOrdersMcpTool(IDraftOrderService draftOrderService) : IMcpTool
{
    public string Name => "search_draft_orders";
    public string Description => "Searches and filters draft orders / B2B quotes by status, customerId, or keyword (PII-minimized; never exposes raw payment link tokens).";
    public string RequiredScope => McpScopes.OrdersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"search":{"type":"string"},"status":{"type":"string","enum":["Open","LinkSent","Completed","Expired","Cancelled"]},"customerId":{"type":"string","format":"uuid"},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":50,"default":20}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["draftNumber", "customerName", "purchaseOrder", "notes", "createdBy"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var canReadCustomers = McpCustomerDetails.CanRead(context);
        DraftOrderStatus? status = null;
        var statusRaw = McpToolJsonHelper.GetOptionalString(arguments, "status");
        if (!string.IsNullOrWhiteSpace(statusRaw))
        {
            status = Enum.Parse<DraftOrderStatus>(statusRaw, ignoreCase: true);
        }

        var result = await draftOrderService.QueryAsync(new DraftOrderQueryParameters
        {
            Search = McpToolJsonHelper.GetOptionalString(arguments, "search"),
            CanSearchCustomerEmail = canReadCustomers,
            Status = status,
            CustomerId = McpToolJsonHelper.GetOptionalGuid(arguments, "customerId"),
            Page = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 1000),
            PageSize = McpToolJsonHelper.GetInt(arguments, "pageSize", 20, 1, 50)
        }, ct);

        return McpToolResult.Ok(new
        {
            page = result.PageIndex,
            totalItems = result.TotalItems,
            totalPages = result.TotalPages,
            withheld = McpCustomerDetails.GetWithheldNote(canReadCustomers),
            items = result.Items.Select(d => new
            {
                d.Id,
                d.DraftNumber,
                status = d.Status.ToString(),
                d.CustomerId,
                customerName = canReadCustomers ? d.BillingAddress?.Name : null,
                maskedCustomerEmail = SearchCustomersMcpTool.MaskEmail(d.CustomerEmail),
                d.CurrencyCode,
                d.SubTotal,
                d.Tax,
                d.Total,
                d.TaxExempt,
                d.ReserveInventory,
                d.ReserveInventoryUntilUtc,
                hasPaymentLink = !string.IsNullOrWhiteSpace(d.PaymentLinkToken),
                d.PaymentLinkExpiresAtUtc,
                d.ConvertedInvoiceId,
                d.PurchaseOrder,
                d.TotalItemCount,
                d.CreatedBy,
                d.DateCreated,
                d.DateUpdated
            }).ToList()
        });
    }
}
