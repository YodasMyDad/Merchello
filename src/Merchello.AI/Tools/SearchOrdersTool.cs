using System.Globalization;
using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Searches Merchello invoices/orders with payment and fulfillment filters.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.SearchOrders,
    "Search Merchello Orders",
    ScopeId = MerchelloAIConstants.ToolScopes.OrdersRead,
    Tags = ["merchello", "orders", "invoices", "search"])]
public sealed class SearchOrdersTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<SearchOrdersArgs>
{
    public override string Description =>
        "Searches Merchello invoices and orders by invoice number, customer, payment status, fulfillment status, source, or date range. Returns invoice totals, payment status, fulfillment summary, and order counts.";

    protected override string? DescribeInvocation(SearchOrdersArgs args)
        => string.IsNullOrWhiteSpace(args.Search)
            ? "Listing Merchello orders"
            : $"Searching Merchello orders for '{args.Search}'";

    protected override async Task<object> ExecuteAsync(
        SearchOrdersArgs args,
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

        InvoicePaymentStatusFilter? paymentFilter = null;
        if (!string.IsNullOrWhiteSpace(args.PaymentStatus))
        {
            if (!Enum.TryParse<InvoicePaymentStatusFilter>(args.PaymentStatus, ignoreCase: true, out var parsedPayment))
            {
                return MerchelloAIToolResults.InvalidArgument(
                    $"Invalid paymentStatus '{args.PaymentStatus}'. Valid values: All, Paid, Unpaid.");
            }

            paymentFilter = parsedPayment;
        }

        InvoiceFulfillmentStatusFilter? fulfillmentFilter = null;
        if (!string.IsNullOrWhiteSpace(args.FulfillmentStatus))
        {
            if (!Enum.TryParse<InvoiceFulfillmentStatusFilter>(args.FulfillmentStatus, ignoreCase: true, out var parsedFulfillment))
            {
                return MerchelloAIToolResults.InvalidArgument(
                    $"Invalid fulfillmentStatus '{args.FulfillmentStatus}'. Valid values: All, Fulfilled, Unfulfilled.");
            }

            fulfillmentFilter = parsedFulfillment;
        }

        DateTime? dateFrom = null;
        if (!string.IsNullOrWhiteSpace(args.FromDate))
        {
            if (!DateTime.TryParse(args.FromDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedFrom))
            {
                return MerchelloAIToolResults.InvalidArgument($"Invalid fromDate '{args.FromDate}'. Expected ISO-8601 date (yyyy-MM-dd).");
            }

            dateFrom = parsedFrom;
        }

        DateTime? dateTo = null;
        if (!string.IsNullOrWhiteSpace(args.ToDate))
        {
            if (!DateTime.TryParse(args.ToDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedTo))
            {
                return MerchelloAIToolResults.InvalidArgument($"Invalid toDate '{args.ToDate}'. Expected ISO-8601 date (yyyy-MM-dd).");
            }

            dateTo = parsedTo;
        }

        var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();
        var paymentService = scope.ServiceProvider.GetRequiredService<IPaymentService>();

        var page = Math.Max(1, args.Page);
        var pageSize = Math.Clamp(args.PageSize, 1, 50);
        var canReadCustomerPii = authorizer.HasPermission(MerchelloPermissions.Customers.Read);

        var results = await invoiceService.QueryInvoices(
            new InvoiceQueryParameters
            {
                Search = args.Search,
                CanSearchCustomerEmail = canReadCustomerPii,
                PaymentStatusFilter = paymentFilter,
                FulfillmentStatusFilter = fulfillmentFilter,
                CustomerId = args.CustomerId,
                SourceType = args.SourceType,
                DateFrom = dateFrom,
                DateTo = dateTo,
                CurrentPage = page,
                AmountPerPage = pageSize
            },
            cancellationToken);

        var items = results.Items.Select(invoice =>
        {
            var paymentDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = invoice.Payments ?? [],
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            });

            var orderStatuses = (invoice.Orders ?? [])
                .Select(o => o.Status.ToString())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new
            {
                invoiceId = invoice.Id,
                invoiceNumber = invoice.InvoiceNumber,
                customerId = invoice.CustomerId,
                customerName = canReadCustomerPii
                    ? MerchelloAIOutputSanitizer.WrapText(invoice.BillingAddress.Name ?? invoice.ShippingAddress.Name)
                    : null,
                customerEmail = MerchelloAIOutputSanitizer.FormatCustomerEmail(
                    invoice.BillingAddress.Email ?? invoice.ShippingAddress.Email,
                    canReadCustomerPii),
                channel = invoice.Channel,
                sourceType = invoice.Source?.Type,
                dateCreatedUtc = invoice.DateCreated,
                currencyCode = invoice.CurrencyCode,
                total = invoice.Total,
                totalInStoreCurrency = invoice.TotalInStoreCurrency,
                storeCurrencyCode = invoice.StoreCurrencyCode,
                paymentStatus = paymentDetails.StatusDisplay,
                balanceDue = paymentDetails.BalanceDue,
                isCancelled = invoice.IsCancelled,
                orderCount = invoice.Orders?.Count ?? 0,
                orderStatuses
            };
        }).ToList();

        return new
        {
            page = results.PageIndex,
            totalPages = results.TotalPages,
            totalItems = results.TotalItems,
            items
        };
    }
}
