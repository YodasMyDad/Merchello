using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetDraftOrderMcpTool(IDraftOrderService draftOrderService) : IMcpTool
{
    public string Name => "get_draft_order";
    public string Description => "Gets full details of a draft order / B2B quote including line items, totals, inventory hold status, and payment link state (PII-minimized; never exposes raw payment link tokens).";
    public string RequiredScope => McpScopes.OrdersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["draftOrderId"],"properties":{"draftOrderId":{"type":"string","format":"uuid"}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["draftNumber", "customerName", "name", "sku", "purchaseOrder", "notes", "discountDescription", "shippingName", "createdBy"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var draftOrderId = McpToolJsonHelper.GetOptionalGuid(arguments, "draftOrderId");
        if (!draftOrderId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid draftOrderId UUID is required.");
        }

        var draft = await draftOrderService.GetByIdAsync(draftOrderId.Value, ct);
        if (draft == null)
        {
            return McpToolResult.Error("not_found", $"Draft order '{draftOrderId}' was not found.");
        }

        var canReadCustomers = McpCustomerDetails.CanRead(context);
        return McpToolResult.Ok(new
        {
            draft.Id,
            draft.DraftNumber,
            status = draft.Status.ToString(),
            draft.CustomerId,
            customerName = canReadCustomers ? draft.BillingAddress?.Name : null,
            withheld = McpCustomerDetails.GetWithheldNote(canReadCustomers),
            maskedCustomerEmail = SearchCustomersMcpTool.MaskEmail(draft.CustomerEmail),
            billingCountryCode = draft.BillingAddress?.CountryCode,
            shippingCountryCode = draft.ShippingAddress?.CountryCode,
            draft.ShippingSameAsBilling,
            draft.CurrencyCode,
            draft.StoreCurrencyCode,
            draft.TaxExempt,
            draft.SelectedShippingOptionId,
            draft.ShippingName,
            draft.ShippingAmount,
            draft.DiscountAmount,
            draft.DiscountDescription,
            draft.SubTotal,
            draft.Tax,
            draft.Total,
            draft.ReserveInventory,
            draft.ReserveInventoryUntilUtc,
            hasPaymentLink = !string.IsNullOrWhiteSpace(draft.PaymentLinkToken),
            draft.PaymentLinkExpiresAtUtc,
            draft.ConvertedInvoiceId,
            draft.PurchaseOrder,
            draft.Notes,
            draft.CreatedBy,
            draft.DateCreated,
            draft.DateUpdated,
            lineItems = (draft.LineItems ?? []).OrderBy(li => li.SortOrder).Select(li => new
            {
                li.Id,
                li.ProductId,
                li.WarehouseId,
                li.Sku,
                li.Name,
                li.Quantity,
                li.UnitPrice,
                li.IsTaxable,
                li.TaxGroupId,
                li.TaxRate,
                lineItemType = li.LineItemType.ToString()
            }).ToList()
        });
    }
}
