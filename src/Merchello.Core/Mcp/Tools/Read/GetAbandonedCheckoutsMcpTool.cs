using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetAbandonedCheckoutsMcpTool(IAbandonedCheckoutService abandonedCheckoutService) : IMcpTool
{
    public string Name => "get_abandoned_checkouts";
    public string Description => "Lists abandoned checkouts with PII-minimized summaries, basket totals, and recovery status (max 25/page).";
    public string RequiredScope => McpScopes.OrdersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"status":{"type":"string","enum":["Active","Abandoned","Recovered","Converted","Expired"]},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":25,"default":15}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["customerName"], StringComparer.OrdinalIgnoreCase);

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
        AbandonedCheckoutStatus? status = null;
        var statusStr = McpToolJsonHelper.GetOptionalString(arguments, "status");
        if (!string.IsNullOrWhiteSpace(statusStr) && Enum.TryParse<AbandonedCheckoutStatus>(statusStr, true, out var parsed))
        {
            status = parsed;
        }

        var page = await abandonedCheckoutService.GetPagedAsync(new AbandonedCheckoutQueryParameters
        {
            Status = status,
            Page = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 1000),
            PageSize = McpToolJsonHelper.GetInt(arguments, "pageSize", 15, 1, 25)
        }, ct);

        return McpToolResult.Ok(new
        {
            page = page.CurrentPage,
            page.PageSize,
            page.TotalItems,
            page.TotalPages,
            withheld = McpCustomerDetails.GetWithheldNote(canReadCustomers),
            items = page.Items.Select(x => new
            {
                x.Id,
                status = x.Status.ToString(),
                customerName = canReadCustomers ? x.CustomerName : null,
                x.BasketTotal,
                x.CurrencyCode,
                x.ItemCount,
                x.RecoveryEmailsSent,
                x.DateAbandoned,
                x.LastActivityUtc
            }).ToList()
        });
    }
}
