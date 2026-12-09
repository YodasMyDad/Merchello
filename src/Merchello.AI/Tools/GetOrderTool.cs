using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Retrieves full read-only details for a Merchello invoice, its fulfillment orders, line items, and shipments.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetOrder,
    "Get Merchello Order Details",
    ScopeId = MerchelloAIConstants.ToolScopes.OrdersRead,
    Tags = ["merchello", "orders", "invoices", "fulfilment"])]
public sealed class GetOrderTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<GetOrderArgs>
{
    public override string Description =>
        "Gets full details for a Merchello invoice by InvoiceId, including financial totals, payment status, customer shipping/billing destinations, fulfillment orders, line items, and shipment tracking.";

    protected override string? DescribeInvocation(GetOrderArgs args)
        => $"Loading Merchello invoice {args.InvoiceId}";

    protected override async Task<object> ExecuteAsync(
        GetOrderArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Orders.Read))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Orders.Read);
        }

        if (await MerchelloAIToolResults.EnsureActiveStoreAccessAsync(scope.ServiceProvider, authorizer, cancellationToken) is { } storeDenied)
        {
            return storeDenied;
        }

        if (args.InvoiceId == Guid.Empty)
        {
            return MerchelloAIToolResults.InvalidArgument("invoiceId must be a valid non-empty GUID.");
        }

        var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();
        var paymentService = scope.ServiceProvider.GetRequiredService<IPaymentService>();

        var invoice = await invoiceService.GetInvoiceAsync(args.InvoiceId, cancellationToken);
        if (invoice is null)
        {
            return MerchelloAIToolResults.NotFound($"Invoice '{args.InvoiceId}' was not found.");
        }

        if (!await MerchelloAIToolResults.HasEntityStoreAccessAsync(scope.ServiceProvider, authorizer, invoice.StoreId, cancellationToken))
        {
            return MerchelloAIToolResults.NotFound($"Invoice '{args.InvoiceId}' was not found.");
        }

        var paymentDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = invoice.Payments ?? [],
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
            StoreCurrencyCode = invoice.StoreCurrencyCode
        });

        return new
        {
            invoiceId = invoice.Id,
            invoiceNumber = invoice.InvoiceNumber,
            customerId = invoice.CustomerId,
            channel = invoice.Channel,
            sourceType = invoice.Source?.Type,
            purchaseOrder = invoice.PurchaseOrder,
            dateCreatedUtc = invoice.DateCreated,
            dueDateUtc = invoice.DueDate,
            isCancelled = invoice.IsCancelled,
            cancellationReason = invoice.CancellationReason,
            currencyCode = invoice.CurrencyCode,
            storeCurrencyCode = invoice.StoreCurrencyCode,
            pricingExchangeRate = invoice.PricingExchangeRate,
            totals = new
            {
                subTotal = invoice.SubTotal,
                discount = invoice.Discount,
                adjustedSubTotal = invoice.AdjustedSubTotal,
                paymentFee = invoice.PaymentFee,
                tax = invoice.Tax,
                total = invoice.Total,
                totalInStoreCurrency = invoice.TotalInStoreCurrency
            },
            payment = new
            {
                status = paymentDetails.StatusDisplay,
                totalPaid = paymentDetails.TotalPaid,
                totalRefunded = paymentDetails.TotalRefunded,
                netPayment = paymentDetails.NetPayment,
                balanceDue = paymentDetails.BalanceDue,
                creditDue = paymentDetails.CreditDue,
                riskLevel = paymentDetails.RiskLevel
            },
            billingDestination = new
            {
                name = invoice.BillingAddress.Name,
                company = invoice.BillingAddress.Company,
                townCity = invoice.BillingAddress.TownCity,
                country = invoice.BillingAddress.Country,
                countryCode = invoice.BillingAddress.CountryCode
            },
            shippingDestination = new
            {
                name = invoice.ShippingAddress.Name,
                company = invoice.ShippingAddress.Company,
                townCity = invoice.ShippingAddress.TownCity,
                country = invoice.ShippingAddress.Country,
                countryCode = invoice.ShippingAddress.CountryCode
            },
            orders = (invoice.Orders ?? []).Select(o => new
            {
                orderId = o.Id,
                warehouseId = o.WarehouseId,
                status = o.Status.ToString(),
                customOrderStatusAlias = o.CustomOrderStatus?.Alias,
                customOrderStatusName = o.CustomOrderStatus?.Name,
                shippingProviderKey = o.ShippingProviderKey,
                shippingServiceName = o.ShippingServiceName,
                shippingCost = o.ShippingCost,
                shippedDateUtc = o.ShippedDate,
                completedDateUtc = o.CompletedDate,
                lineItems = (o.LineItems ?? []).Select(li => new
                {
                    li.Sku,
                    li.Name,
                    lineItemType = li.LineItemType.ToString(),
                    li.Quantity,
                    unitAmount = li.Amount,
                    li.TaxRate
                }).ToList(),
                shipments = (o.Shipments ?? []).Select(s => new
                {
                    shipmentId = s.Id,
                    status = s.Status.ToString(),
                    s.Carrier,
                    s.TrackingNumber,
                    s.TrackingUrl,
                    shippedDateUtc = s.ShippedDate,
                    actualDeliveryDateUtc = s.ActualDeliveryDate
                }).ToList()
            }).ToList()
        };
    }
}
