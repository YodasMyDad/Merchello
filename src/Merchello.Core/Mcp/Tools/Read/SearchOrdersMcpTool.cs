using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;

namespace Merchello.Core.Mcp.Tools.Read;

public class SearchOrdersMcpTool(
    IInvoiceService invoiceService,
    IPaymentService paymentService) : IMcpTool
{
    public string Name => "search_orders";
    public string Description => "Searches invoices/orders with PII-minimized summaries and authoritative payment status (max 25/page).";
    public string RequiredScope => McpScopes.OrdersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"search":{"type":"string"},"paymentStatus":{"type":"string","enum":["paid","unpaid"]},"fulfillmentStatus":{"type":"string","enum":["fulfilled","unfulfilled"]},"sourceType":{"type":"string"},"dateFromUtc":{"type":"string","format":"date-time"},"dateToUtc":{"type":"string","format":"date-time"},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":25,"default":15}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        ["invoiceNumber", "customerName", "channel", "purchaseOrder"],
        StringComparer.OrdinalIgnoreCase);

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
        var paymentFilter = McpToolJsonHelper.GetOptionalString(arguments, "paymentStatus")?.ToLowerInvariant() switch
        {
            "paid" => InvoicePaymentStatusFilter.Paid,
            "unpaid" => InvoicePaymentStatusFilter.Unpaid,
            _ => (InvoicePaymentStatusFilter?)null
        };

        var fulfillmentFilter = McpToolJsonHelper.GetOptionalString(arguments, "fulfillmentStatus")?.ToLowerInvariant() switch
        {
            "fulfilled" => InvoiceFulfillmentStatusFilter.Fulfilled,
            "unfulfilled" => InvoiceFulfillmentStatusFilter.Unfulfilled,
            _ => (InvoiceFulfillmentStatusFilter?)null
        };

        var page = await invoiceService.QueryInvoices(new InvoiceQueryParameters
        {
            Search = McpToolJsonHelper.GetOptionalString(arguments, "search"),
            CanSearchCustomerEmail = canReadCustomers,
            PaymentStatusFilter = paymentFilter,
            FulfillmentStatusFilter = fulfillmentFilter,
            SourceType = McpToolJsonHelper.GetOptionalString(arguments, "sourceType"),
            DateFrom = McpToolJsonHelper.GetOptionalDateTimeUtc(arguments, "dateFromUtc"),
            DateTo = McpToolJsonHelper.GetOptionalDateTimeUtc(arguments, "dateToUtc"),
            CurrentPage = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 1000),
            AmountPerPage = McpToolJsonHelper.GetInt(arguments, "pageSize", 15, 1, 25)
        }, ct);

        var items = page.Items.Select(inv =>
        {
            var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = inv.Payments ?? [],
                InvoiceTotal = inv.Total,
                CurrencyCode = inv.CurrencyCode,
                InvoiceTotalInStoreCurrency = inv.TotalInStoreCurrency,
                StoreCurrencyCode = inv.StoreCurrencyCode
            });

            return new
            {
                invoiceId = inv.Id,
                invoiceNumber = inv.InvoiceNumber,
                dateCreatedUtc = inv.DateCreated,
                customerId = inv.CustomerId,
                customerName = canReadCustomers ? inv.BillingAddress?.Name : null,
                shippingCountryCode = inv.ShippingAddress?.CountryCode,
                currencyCode = inv.CurrencyCode,
                subTotal = inv.SubTotal,
                tax = inv.Tax,
                total = inv.Total,
                totalInStoreCurrency = inv.TotalInStoreCurrency,
                storeCurrencyCode = inv.StoreCurrencyCode,
                paymentStatus = paymentStatus.Status.ToString(),
                balanceDue = paymentStatus.BalanceDue,
                isCancelled = inv.IsCancelled,
                sourceType = inv.Source?.Type,
                channel = inv.Channel,
                purchaseOrder = inv.PurchaseOrder,
                orderCount = inv.Orders?.Count ?? 0,
                orderStatuses = (inv.Orders ?? []).Select(o => o.Status.ToString()).Distinct().ToList()
            };
        }).ToList();

        return McpToolResult.Ok(new
        {
            page = page.PageIndex,
            totalPages = page.TotalPages,
            totalItems = page.TotalItems,
            withheld = McpCustomerDetails.GetWithheldNote(canReadCustomers),
            items
        });
    }
}
