using System.Text.Json;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetOrderMcpTool(
    IInvoiceService invoiceService,
    IPaymentService paymentService,
    IStoreContext? storeContext = null) : IMcpTool
{
    public string Name => "get_order";
    public string Description => "Gets detailed invoice/order summary, line items, shipments, notes, and authoritative payment status (strips payment tokens and minimizes PII).";
    public string RequiredScope => McpScopes.OrdersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["invoiceId"],"properties":{"invoiceId":{"type":"string","format":"uuid"}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        ["invoiceNumber", "customerName", "name", "sku", "description", "author", "carrier", "trackingNumber", "purchaseOrder"],
        StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var invoiceId = McpToolJsonHelper.GetOptionalGuid(arguments, "invoiceId");
        if (!invoiceId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid invoiceId UUID is required.");
        }

        var invoice = await invoiceService.GetInvoiceAsync(invoiceId.Value, ct);
        if (invoice == null || !invoice.StoreId.MatchesStoreScope(storeContext))
        {
            return McpToolResult.Error("not_found", $"Invoice '{invoiceId}' was not found.");
        }

        var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = invoice.Payments ?? [],
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
            StoreCurrencyCode = invoice.StoreCurrencyCode
        });

        var prices = ShownLinePrices.For(invoice, currencyService: null);
        var charges = ShownInvoiceCharges.For(invoice, prices, currencyService: null);
        var canReadCustomers = McpCustomerDetails.CanRead(context);
        return McpToolResult.Ok(new
        {
            invoiceId = invoice.Id,
            invoiceNumber = invoice.InvoiceNumber,
            dateCreatedUtc = invoice.DateCreated,
            dueDateUtc = invoice.DueDate,
            isCancelled = invoice.IsCancelled,
            customerId = invoice.CustomerId,
            customerName = canReadCustomers ? invoice.BillingAddress?.Name : null,
            withheld = McpCustomerDetails.GetWithheldNote(canReadCustomers),
            billingCountryCode = invoice.BillingAddress?.CountryCode,
            shippingCountryCode = invoice.ShippingAddress?.CountryCode,
            shippingRegionCode = invoice.ShippingAddress?.CountyState?.RegionCode,
            currencyCode = invoice.CurrencyCode,
            storeCurrencyCode = invoice.StoreCurrencyCode,
            pricingExchangeRate = invoice.PricingExchangeRate,
            pricesIncludeTax = invoice.PricesIncludeTax,
            subTotal = prices.SubTotal,
            discount = prices.Discount,
            shipping = charges.Shipping,
            paymentFee = charges.PaymentFee,
            tax = invoice.Tax,
            adjustmentsAfterTax = charges.AdjustmentsAfterTax,
            total = invoice.Total,
            totalInStoreCurrency = invoice.TotalInStoreCurrency,
            sourceType = invoice.Source?.Type,
            purchaseOrder = invoice.PurchaseOrder,
            paymentStatus = new
            {
                status = paymentStatus.Status.ToString(),
                totalPaid = paymentStatus.TotalPaid,
                totalRefunded = paymentStatus.TotalRefunded,
                netPayment = paymentStatus.NetPayment,
                balanceDue = paymentStatus.BalanceDue
            },
            payments = (invoice.Payments ?? []).Select(p => new
            {
                p.Id,
                paymentType = p.PaymentType.ToString(),
                p.PaymentMethod,
                p.PaymentProviderAlias,
                p.Amount,
                p.CurrencyCode,
                p.PaymentSuccess,
                p.DateCreated
            }).ToList(),
            orders = (invoice.Orders ?? []).Select(o => new
            {
                o.Id,
                status = o.Status.ToString(),
                o.WarehouseId,
                o.ShippingCost,
                o.ShippingProviderKey,
                o.ShippingServiceCode,
                o.ShippingServiceName,
                o.FulfilmentProviderReference,
                lineItems = (o.LineItems ?? []).Select(li => new
                {
                    li.Id,
                    li.ProductId,
                    li.Sku,
                    li.Name,
                    li.Quantity,
                    Amount = prices.UnitAmount(li),
                    lineTotal = prices.TotalAmount(li),
                    lineItemType = li.LineItemType.ToString()
                }).ToList(),
                shipments = (o.Shipments ?? []).Select(s => new
                {
                    s.Id,
                    status = s.Status.ToString(),
                    s.Carrier,
                    s.TrackingNumber,
                    s.ShippedDate,
                    s.ActualDeliveryDate
                }).ToList()
            }).ToList(),
            notes = (invoice.Notes ?? []).Select(n => new
            {
                n.DateCreated,
                n.Author,
                n.Description,
                n.VisibleToCustomer
            }).ToList()
        });
    }
}
