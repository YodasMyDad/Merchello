using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetGiftCardMcpTool(IGiftCardService giftCardService) : IMcpTool
{
    public string Name => "get_gift_card";
    public string Description => "Gets a gift card's balance, status, validity dates, and transaction ledger. Full gift card code and PIN are strictly masked/omitted.";
    public string RequiredScope => McpScopes.OrdersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Read, MerchelloPermissions.Discounts.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["giftCardId"],"properties":{"giftCardId":{"type":"string","format":"uuid"}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["recipientName", "personalMessage", "description", "performedBy", "batchNumber"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var giftCardId = McpToolJsonHelper.GetOptionalGuid(arguments, "giftCardId");
        if (!giftCardId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid giftCardId UUID is required.");
        }

        var gc = await giftCardService.GetGiftCardAsync(giftCardId.Value, ct);
        if (gc == null)
        {
            return McpToolResult.Error("not_found", $"Gift card '{giftCardId}' was not found.");
        }

        var transactions = await giftCardService.GetTransactionsAsync(gc.Id, ct);
        var canReadCustomers = McpCustomerDetails.CanRead(context);
        return McpToolResult.Ok(new
        {
            gc.Id,
            maskedCode = giftCardService.MaskCode(gc.Code),
            hasPin = !string.IsNullOrWhiteSpace(gc.PinHash),
            cardType = gc.CardType.ToString(),
            status = gc.Status.ToString(),
            gc.InitialBalance,
            gc.CurrentBalance,
            gc.CurrencyCode,
            gc.IsReloadable,
            gc.PurchasedByCustomerId,
            gc.IssuedToCustomerId,
            recipientName = canReadCustomers ? gc.RecipientName : null,
            maskedRecipientEmail = SearchCustomersMcpTool.MaskEmail(gc.RecipientEmail),
            personalMessage = canReadCustomers ? gc.PersonalMessage : null,
            withheld = McpCustomerDetails.GetWithheldNote(canReadCustomers),
            gc.SourceInvoiceId,
            gc.BatchNumber,
            gc.ActivationDate,
            gc.ExpirationDate,
            gc.DateCreated,
            transactions = transactions.Select(t => new
            {
                t.Id,
                transactionType = t.TransactionType.ToString(),
                t.Amount,
                t.BalanceAfter,
                t.InvoiceId,
                t.PaymentId,
                t.Description,
                t.PerformedBy,
                t.DateCreated
            }).ToList()
        });
    }
}
