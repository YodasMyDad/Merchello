using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Accounting.Helpers;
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

        var resolvedStore = await MerchelloAIStoreScopeHelper.ResolveStoreScopeAsync(
            scope.ServiceProvider,
            authorizer,
            args.StoreKey,
            cancellationToken);
        if (resolvedStore.ErrorResult is not null)
        {
            return resolvedStore.ErrorResult;
        }

        using var storeScope = MerchelloAIStoreScopeHelper.BeginResolvedStoreScope(
            scope.ServiceProvider,
            resolvedStore);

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

        // The same amounts as on the order page and in the MCP tool: they add up to the total
        var prices = ShownLinePrices.For(invoice, currencyService: null);
        var charges = ShownInvoiceCharges.For(invoice, prices, currencyService: null);
        var canReadCustomerPii = authorizer.HasPermission(MerchelloPermissions.Customers.Read);

        return new
        {
            invoiceId = invoice.Id,
            withheld = MerchelloAIToolResults.GetWithheldCustomerNote(canReadCustomerPii),
            invoiceNumber = invoice.InvoiceNumber,
            customerId = invoice.CustomerId,
            channel = invoice.Channel,
            sourceType = invoice.Source?.Type,
            purchaseOrder = MerchelloAIOutputSanitizer.WrapText(invoice.PurchaseOrder),
            dateCreatedUtc = invoice.DateCreated,
            dueDateUtc = invoice.DueDate,
            isCancelled = invoice.IsCancelled,
            cancellationReason = MerchelloAIOutputSanitizer.WrapText(invoice.CancellationReason),
            currencyCode = invoice.CurrencyCode,
            storeCurrencyCode = invoice.StoreCurrencyCode,
            pricingExchangeRate = invoice.PricingExchangeRate,
            totals = new
            {
                pricesIncludeTax = invoice.PricesIncludeTax,
                subTotal = prices.SubTotal,
                discount = prices.Discount,
                adjustedSubTotal = prices.SubTotal - prices.Discount,
                shipping = charges.Shipping,
                paymentFee = charges.PaymentFee,
                tax = invoice.Tax,
                adjustmentsAfterTax = charges.AdjustmentsAfterTax,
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
                name = canReadCustomerPii ? MerchelloAIOutputSanitizer.WrapText(invoice.BillingAddress.Name) : null,
                company = canReadCustomerPii ? MerchelloAIOutputSanitizer.WrapText(invoice.BillingAddress.Company) : null,
                townCity = MerchelloAIOutputSanitizer.WrapText(invoice.BillingAddress.TownCity),
                country = invoice.BillingAddress.Country,
                countryCode = invoice.BillingAddress.CountryCode
            },
            shippingDestination = new
            {
                name = canReadCustomerPii ? MerchelloAIOutputSanitizer.WrapText(invoice.ShippingAddress.Name) : null,
                company = canReadCustomerPii ? MerchelloAIOutputSanitizer.WrapText(invoice.ShippingAddress.Company) : null,
                townCity = MerchelloAIOutputSanitizer.WrapText(invoice.ShippingAddress.TownCity),
                country = invoice.ShippingAddress.Country,
                countryCode = invoice.ShippingAddress.CountryCode
            },
            orders = (invoice.Orders ?? []).Select(o => new
            {
                orderId = o.Id,
                warehouseId = o.WarehouseId,
                status = o.Status.ToString(),
                customOrderStatusAlias = o.CustomOrderStatus?.Alias,
                customOrderStatusName = MerchelloAIOutputSanitizer.WrapText(o.CustomOrderStatus?.Name),
                shippingProviderKey = o.ShippingProviderKey,
                shippingServiceName = MerchelloAIOutputSanitizer.WrapText(o.ShippingServiceName),
                shippingCost = o.ShippingCost,
                shippedDateUtc = o.ShippedDate,
                completedDateUtc = o.CompletedDate,
                lineItems = (o.LineItems ?? []).Select(li => new
                {
                    Sku = MerchelloAIOutputSanitizer.WrapText(li.Sku),
                    Name = MerchelloAIOutputSanitizer.WrapText(li.Name),
                    lineItemType = li.LineItemType.ToString(),
                    li.Quantity,
                    unitAmount = prices.UnitAmount(li),
                    lineTotal = prices.TotalAmount(li),
                    li.TaxRate
                }).ToList(),
                shipments = (o.Shipments ?? []).Select(s => new
                {
                    shipmentId = s.Id,
                    status = s.Status.ToString(),
                    Carrier = MerchelloAIOutputSanitizer.WrapText(s.Carrier),
                    TrackingNumber = MerchelloAIOutputSanitizer.WrapText(s.TrackingNumber),
                    TrackingUrl = MerchelloAIOutputSanitizer.RedactText(s.TrackingUrl),
                    shippedDateUtc = s.ShippedDate,
                    actualDeliveryDateUtc = s.ActualDeliveryDate
                }).ToList()
            }).ToList()
        };
    }
}
