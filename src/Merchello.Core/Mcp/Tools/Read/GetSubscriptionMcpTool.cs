using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Subscriptions.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetSubscriptionMcpTool(ISubscriptionService subscriptionService) : IMcpTool
{
    public string Name => "get_subscription";
    public string Description => "Gets detailed subscription status, billing schedule, cancellation/pause metadata, and renewal invoice history (PII-minimized; strips provider customer tokens).";
    public string RequiredScope => McpScopes.OrdersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["subscriptionId"],"properties":{"subscriptionId":{"type":"string","format":"uuid"}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["customerName", "planName", "productName", "cancellationReason", "lastPaymentFailureReason"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var subscriptionId = McpToolJsonHelper.GetOptionalGuid(arguments, "subscriptionId");
        if (!subscriptionId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid subscriptionId UUID is required.");
        }

        var detail = await subscriptionService.GetDetailByIdAsync(subscriptionId.Value, ct);
        if (detail == null)
        {
            return McpToolResult.Error("not_found", $"Subscription '{subscriptionId}' was not found.");
        }

        var canReadCustomers = McpCustomerDetails.CanRead(context);
        return McpToolResult.Ok(new
        {
            detail.Id,
            detail.CustomerId,
            customerName = canReadCustomers ? detail.CustomerName : null,
            withheld = McpCustomerDetails.GetWithheldNote(canReadCustomers),
            maskedEmail = SearchCustomersMcpTool.MaskEmail(detail.CustomerEmail),
            detail.ProductId,
            detail.ProductName,
            detail.ProductSku,
            detail.IsDigitalProduct,
            detail.PlanName,
            detail.PaymentProviderAlias,
            status = detail.Status.ToString(),
            detail.StatusLabel,
            billingInterval = detail.BillingInterval.ToString(),
            detail.BillingIntervalCount,
            detail.Amount,
            detail.CurrencyCode,
            detail.AmountInStoreCurrency,
            detail.Quantity,
            detail.HasTrial,
            detail.TrialEndsAt,
            detail.CurrentPeriodStart,
            detail.CurrentPeriodEnd,
            detail.NextBillingDate,
            detail.CancelAtPeriodEnd,
            detail.CancelledAt,
            detail.EndedAt,
            detail.CancellationReason,
            detail.IsPaused,
            detail.PausedAt,
            detail.ResumeAt,
            detail.PaymentFailureCount,
            detail.LastPaymentFailedAtUtc,
            detail.LastPaymentFailureReason,
            detail.Capabilities,
            detail.DateCreated,
            detail.DateUpdated,
            invoices = detail.Invoices.Select(inv => new
            {
                inv.Id,
                inv.InvoiceId,
                inv.InvoiceNumber,
                inv.Total,
                inv.CurrencyCode,
                inv.PeriodStart,
                inv.PeriodEnd,
                inv.DateCreated
            }).ToList()
        });
    }
}
