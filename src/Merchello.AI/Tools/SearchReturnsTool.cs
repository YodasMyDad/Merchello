using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Returns.Extensions;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Searches Merchello Return Merchandise Authorizations (RMAs) with status, type, and search filters.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.SearchReturns,
    "Search Merchello Returns",
    ScopeId = MerchelloAIConstants.ToolScopes.OrdersRead,
    Tags = ["merchello", "returns", "rma", "orders", "search"])]
public sealed class SearchReturnsTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<SearchReturnsArgs>
{
    public override string Description =>
        "Searches Merchello returns (RMAs) by RMA number, invoice number, customer, status, or return type. Returns status, return type, item counts, and refund totals.";

    protected override string? DescribeInvocation(SearchReturnsArgs args)
        => string.IsNullOrWhiteSpace(args.Search)
            ? "Listing Merchello returns"
            : $"Searching Merchello returns for '{args.Search}'";

    protected override async Task<object> ExecuteAsync(
        SearchReturnsArgs args,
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

        ReturnStatus? parsedStatus = null;
        if (!string.IsNullOrWhiteSpace(args.Status))
        {
            if (!Enum.TryParse<ReturnStatus>(args.Status, ignoreCase: true, out var status))
            {
                return MerchelloAIToolResults.InvalidArgument(
                    $"Invalid status '{args.Status}'. Valid values: Requested, Pending, Approved, Rejected, InTransit, Received, Processing, Completed, Cancelled.");
            }

            parsedStatus = status;
        }

        ReturnType? parsedType = null;
        if (!string.IsNullOrWhiteSpace(args.ReturnType))
        {
            if (!Enum.TryParse<ReturnType>(args.ReturnType, ignoreCase: true, out var type))
            {
                return MerchelloAIToolResults.InvalidArgument(
                    $"Invalid returnType '{args.ReturnType}'. Valid values: Refund, Exchange, StoreCredit.");
            }

            parsedType = type;
        }

        var returnService = scope.ServiceProvider.GetRequiredService<IReturnService>();
        var canReadCustomerPii = authorizer.HasPermission(MerchelloPermissions.Customers.Read);
        var page = Math.Max(1, args.Page);
        var pageSize = Math.Clamp(args.PageSize, 1, 50);

        var results = await returnService.QueryReturnsAsync(
            new ReturnQueryParameters
            {
                Search = args.Search,
                Status = parsedStatus,
                ReturnType = parsedType,
                InvoiceId = args.InvoiceId,
                CustomerId = args.CustomerId,
                Page = page,
                PageSize = pageSize,
                CanSearchCustomerEmail = canReadCustomerPii
            },
            cancellationToken);

        var items = results.Items.Select(ret => new
        {
            returnId = ret.Id,
            rmaNumber = ret.RmaNumber,
            invoiceId = ret.InvoiceId,
            invoiceNumber = ret.Invoice?.InvoiceNumber,
            customerId = ret.CustomerId,
            customerName = canReadCustomerPii ? MerchelloAIOutputSanitizer.WrapText(ret.Invoice?.BillingAddress?.Name) : null,
            customerEmail = MerchelloAIOutputSanitizer.FormatCustomerEmail(ret.Invoice?.BillingAddress?.Email, canReadCustomerPii),
            status = ret.Status.ToString(),
            statusLabel = ret.Status.GetStatusLabel(),
            returnType = ret.ReturnType.ToString(),
            currencyCode = ret.CurrencyCode,
            refundAmount = ret.RefundAmount,
            restockingFee = ret.RestockingFee,
            itemCount = ret.LineItems?.Sum(li => li.QuantityRequested) ?? 0,
            dateRequestedUtc = ret.DateRequested,
            dateCompletedUtc = ret.DateCompleted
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
