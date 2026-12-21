using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Lists abandoned checkouts with recovery status, basket totals, and email send counts.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetAbandonedCheckouts,
    "Get Merchello Abandoned Checkouts",
    ScopeId = MerchelloAIConstants.ToolScopes.OrdersRead,
    Tags = ["merchello", "checkout", "abandoned", "recovery"])]
public sealed class GetAbandonedCheckoutsTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<GetAbandonedCheckoutsArgs>
{
    public override string Description =>
        "Gets Merchello abandoned checkouts with customer contact, basket value, item count, recovery status, and recovery emails sent.";

    protected override string? DescribeInvocation(GetAbandonedCheckoutsArgs args)
        => "Querying Merchello abandoned checkouts";

    protected override async Task<object> ExecuteAsync(
        GetAbandonedCheckoutsArgs args,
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

        AbandonedCheckoutStatus? statusFilter = null;
        if (!string.IsNullOrWhiteSpace(args.Status))
        {
            if (!Enum.TryParse<AbandonedCheckoutStatus>(args.Status, ignoreCase: true, out var parsedStatus))
            {
                return MerchelloAIToolResults.InvalidArgument(
                    $"Invalid status '{args.Status}'. Valid values: Active, Abandoned, Recovered, Converted, Expired.");
            }

            statusFilter = parsedStatus;
        }

        var page = Math.Max(1, args.Page);
        var pageSize = Math.Clamp(args.PageSize, 1, 50);
        var canReadCustomerPii = authorizer.HasPermission(MerchelloPermissions.Customers.Read);

        var abandonedCheckoutService = scope.ServiceProvider.GetRequiredService<IAbandonedCheckoutService>();
        var result = await abandonedCheckoutService.GetPagedAsync(
            new AbandonedCheckoutQueryParameters
            {
                Search = args.Search,
                CanSearchCustomerEmail = canReadCustomerPii,
                Status = statusFilter,
                MinValue = args.MinValue,
                Page = page,
                PageSize = pageSize
            },
            cancellationToken);

        return new
        {
            page = result.CurrentPage,
            totalPages = result.TotalPages,
            totalItems = result.TotalItems,
            items = result.Items.Select(a => new
            {
                id = a.Id,
                customerEmailMasked = AbandonedCheckoutService.MaskEmail(a.CustomerEmail),
                customerName = !canReadCustomerPii || string.IsNullOrWhiteSpace(a.CustomerName)
                    ? null
                    : MerchelloAIOutputSanitizer.WrapText(a.CustomerName),
                basketTotal = a.BasketTotal,
                formattedTotal = a.FormattedTotal,
                currencyCode = a.CurrencyCode,
                itemCount = a.ItemCount,
                status = a.StatusDisplay,
                acceptsMarketing = a.AcceptsMarketing,
                isUnsubscribed = a.IsUnsubscribed,
                lastActivityUtc = a.LastActivityUtc,
                dateAbandonedUtc = a.DateAbandoned,
                recoveryEmailsSent = a.RecoveryEmailsSent
            }).ToList()
        };
    }
}
