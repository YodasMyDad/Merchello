using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;

namespace Merchello.Core.Mcp.Tools.Read;

public class SearchSubscriptionsMcpTool(ISubscriptionService subscriptionService) : IMcpTool
{
    public string Name => "search_subscriptions";
    public string Description => "Searches and filters recurring subscriptions by status, payment provider, customerId, or keyword (PII-minimized).";
    public string RequiredScope => McpScopes.OrdersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"search":{"type":"string"},"status":{"type":"string","enum":["Trialing","Active","PastDue","Paused","Cancelled","Ended","Unpaid"]},"paymentProviderAlias":{"type":"string"},"customerId":{"type":"string","format":"uuid"},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":50,"default":20}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["customerName", "planName"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        SubscriptionStatus? status = null;
        var statusRaw = McpToolJsonHelper.GetOptionalString(arguments, "status");
        if (!string.IsNullOrWhiteSpace(statusRaw))
        {
            if (!Enum.TryParse<SubscriptionStatus>(statusRaw, ignoreCase: true, out var parsed))
            {
                return McpToolResult.Error("invalid_params", $"Unknown subscription status '{statusRaw}'.");
            }
            status = parsed;
        }

        var result = await subscriptionService.QueryAsync(new SubscriptionQueryParameters
        {
            Search = McpToolJsonHelper.GetOptionalString(arguments, "search"),
            Status = status,
            PaymentProviderAlias = McpToolJsonHelper.GetOptionalString(arguments, "paymentProviderAlias"),
            CustomerId = McpToolJsonHelper.GetOptionalGuid(arguments, "customerId"),
            Page = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 1000),
            PageSize = McpToolJsonHelper.GetInt(arguments, "pageSize", 20, 1, 50)
        }, ct);

        return McpToolResult.Ok(new
        {
            page = result.PageIndex,
            totalItems = result.TotalItems,
            totalPages = result.TotalPages,
            items = result.Items.Select(s => new
            {
                s.Id,
                s.CustomerId,
                customerName = s.CustomerName,
                maskedEmail = SearchCustomersMcpTool.MaskEmail(s.CustomerEmail),
                s.ProductId,
                s.PlanName,
                s.PaymentProviderAlias,
                status = s.Status.ToString(),
                s.StatusLabel,
                billingInterval = s.BillingInterval.ToString(),
                s.BillingIntervalCount,
                s.Amount,
                s.CurrencyCode,
                s.AmountInStoreCurrency,
                s.Quantity,
                s.HasTrial,
                s.TrialEndsAt,
                s.CurrentPeriodStart,
                s.CurrentPeriodEnd,
                s.NextBillingDate,
                s.CancelAtPeriodEnd,
                s.IsPaused,
                s.DateCreated
            }).ToList()
        });
    }
}
