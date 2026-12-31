using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class SearchGiftCardsMcpTool(IGiftCardService giftCardService) : IMcpTool
{
    public string Name => "search_gift_cards";
    public string Description => "Searches and filters gift cards by status, card type, batch number, or customerId. Gift card codes are strictly masked and PINs are never exposed.";
    public string RequiredScope => McpScopes.OrdersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Read, MerchelloPermissions.Discounts.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"search":{"type":"string","description":"Optional search against recipient name or batch number (never searches raw codes or emails)."},"status":{"type":"string","enum":["Inactive","Active","Suspended","Depleted","Expired","Cancelled"]},"cardType":{"type":"string","enum":["Digital","Physical"]},"batchNumber":{"type":"string"},"customerId":{"type":"string","format":"uuid"},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":50,"default":20}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["recipientName", "batchNumber"], StringComparer.OrdinalIgnoreCase);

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
        GiftCardStatus? status = null;
        var statusRaw = McpToolJsonHelper.GetOptionalString(arguments, "status");
        if (!string.IsNullOrWhiteSpace(statusRaw))
        {
            status = Enum.Parse<GiftCardStatus>(statusRaw, ignoreCase: true);
        }

        GiftCardType? cardType = null;
        var typeRaw = McpToolJsonHelper.GetOptionalString(arguments, "cardType");
        if (!string.IsNullOrWhiteSpace(typeRaw))
        {
            cardType = Enum.Parse<GiftCardType>(typeRaw, ignoreCase: true);
        }

        var result = await giftCardService.QueryGiftCardsAsync(new GiftCardQueryParameters
        {
            Search = McpToolJsonHelper.GetOptionalString(arguments, "search"),
            CanSearchCustomerEmail = canReadCustomers,
            ExcludeSensitiveCodeSearch = true,
            Status = status,
            CardType = cardType,
            BatchNumber = McpToolJsonHelper.GetOptionalString(arguments, "batchNumber"),
            CustomerId = McpToolJsonHelper.GetOptionalGuid(arguments, "customerId"),
            Page = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 1000),
            PageSize = McpToolJsonHelper.GetInt(arguments, "pageSize", 20, 1, 50)
        }, ct);

        return McpToolResult.Ok(new
        {
            page = result.PageIndex,
            totalItems = result.TotalItems,
            totalPages = result.TotalPages,
            securityNote = "Full gift card codes and PINs are never exposed via MCP.",
            withheld = McpCustomerDetails.GetWithheldNote(canReadCustomers),
            items = result.Items.Select(gc => new
            {
                gc.Id,
                maskedCode = giftCardService.MaskCode(gc.Code),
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
                gc.BatchNumber,
                gc.ActivationDate,
                gc.ExpirationDate,
                gc.DateCreated
            }).ToList()
        });
    }
}
