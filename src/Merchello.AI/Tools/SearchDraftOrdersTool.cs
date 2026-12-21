using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Searches and lists Merchello draft orders and B2B quotes.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.SearchDraftOrders,
    "Search Merchello Draft Orders",
    ScopeId = MerchelloAIConstants.ToolScopes.OrdersRead,
    Tags = ["merchello", "draft-orders", "quotes", "orders", "b2b"])]
public sealed class SearchDraftOrdersTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<SearchDraftOrdersArgs>
{
    public override string Description =>
        "Searches Merchello draft orders and B2B quotes with optional status, search term, or customer filters.";

    protected override string? DescribeInvocation(SearchDraftOrdersArgs args)
        => string.IsNullOrWhiteSpace(args.Status)
            ? "Searching Merchello draft orders"
            : $"Searching {args.Status} Merchello draft orders";

    protected override async Task<object> ExecuteAsync(
        SearchDraftOrdersArgs args,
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

        DraftOrderStatus? statusFilter = null;
        if (!string.IsNullOrWhiteSpace(args.Status))
        {
            if (!Enum.TryParse<DraftOrderStatus>(args.Status, ignoreCase: true, out var parsed))
            {
                return MerchelloAIToolResults.InvalidArgument(
                    $"Invalid status '{args.Status}'. Valid values: Open, LinkSent, Completed, Expired, Cancelled.");
            }

            statusFilter = parsed;
        }

        var canReadCustomerPii = authorizer.HasPermission(MerchelloPermissions.Customers.Read);
        var draftOrderService = scope.ServiceProvider.GetRequiredService<IDraftOrderService>();
        var result = await draftOrderService.QueryAsync(new DraftOrderQueryParameters
        {
            Search = args.Search,
            CanSearchCustomerEmail = canReadCustomerPii,
            Status = statusFilter,
            CustomerId = args.CustomerId,
            Page = Math.Max(1, args.Page),
            PageSize = Math.Clamp(args.PageSize, 1, 50)
        }, cancellationToken);

        return new
        {
            page = result.PageIndex,
            totalPages = result.TotalPages,
            totalItems = result.TotalItems,
            items = result.Items.Select(d => new
            {
                draftOrderId = d.Id,
                draftNumber = d.DraftNumber,
                status = d.Status.ToString(),
                customerId = d.CustomerId,
                customerEmail = MerchelloAIOutputSanitizer.FormatCustomerEmail(d.CustomerEmail, canReadCustomerPii),
                currencyCode = d.CurrencyCode,
                total = d.Total,
                itemCount = d.TotalItemCount,
                convertedInvoiceId = d.ConvertedInvoiceId,
                paymentLinkExpiresAtUtc = d.PaymentLinkExpiresAtUtc,
                dateCreatedUtc = d.DateCreated
            }).ToList()
        };
    }
}
