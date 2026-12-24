using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Searches recurring customer subscriptions and returns MRR summary metrics (P5.1).
/// Singleton-safe: resolves all scoped services inside <see cref="IServiceScopeFactory"/>.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.SearchSubscriptions,
    "Search Subscriptions",
    ScopeId = MerchelloAIConstants.ToolScopes.OrdersRead,
    Tags = ["merchello", "subscriptions", "recurring", "mrr", "orders"])]
public sealed class SearchSubscriptionsTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<SearchSubscriptionsArgs>
{
    public override string Description =>
        "Searches recurring customer subscriptions (status, provider, billing interval, next billing date) and returns active MRR summary metrics.";

    protected override string? DescribeInvocation(SearchSubscriptionsArgs args) =>
        string.IsNullOrWhiteSpace(args.Search)
            ? "Searching Merchello subscriptions"
            : $"Searching Merchello subscriptions for '{args.Search}'";

    protected override async Task<object> ExecuteAsync(
        SearchSubscriptionsArgs args,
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

        var subscriptionService = scope.ServiceProvider.GetService<ISubscriptionService>();
        if (subscriptionService == null)
        {
            return new { totalCount = 0, items = Array.Empty<object>() };
        }

        if (!MerchelloAIToolResults.TryParseFilter<SubscriptionStatus>(args.Status, "status", out var parsedStatus, out var statusError))
        {
            return statusError;
        }

        var canReadCustomerPii = authorizer.HasPermission(MerchelloPermissions.Customers.Read);

        var page = await subscriptionService.QueryAsync(new SubscriptionQueryParameters
        {
            Status = parsedStatus,
            PaymentProviderAlias = args.ProviderAlias,
            Search = args.Search,
            CanSearchCustomerEmail = canReadCustomerPii,
            Page = 1,
            PageSize = Math.Clamp(args.PageSize, 1, 50)
        }, cancellationToken);

        var metrics = await subscriptionService.GetMetricsAsync(cancellationToken);

        return new
        {
            totalCount = page.TotalItems,
            withheld = MerchelloAIToolResults.GetWithheldCustomerNote(canReadCustomerPii),
            metrics = new
            {
                metrics.ActiveCount,
                metrics.TrialingCount,
                metrics.PastDueCount,
                metrics.PausedCount,
                metrics.CancelledCount,
                metrics.UnpaidCount,
                metrics.MonthlyRecurringRevenueInStoreCurrency,
                metrics.AnnualRecurringRevenueInStoreCurrency,
                metrics.StoreCurrencyCode
            },
            items = page.Items.Select(s => new
            {
                s.Id,
                PlanName = MerchelloAIOutputSanitizer.WrapText(s.PlanName),
                CustomerEmail = MerchelloAIOutputSanitizer.FormatCustomerEmail(s.CustomerEmail, canReadCustomerPii),
                status = s.StatusLabel,
                s.PaymentProviderAlias,
                interval = $"{s.BillingIntervalCount} {s.BillingInterval}",
                s.Amount,
                s.CurrencyCode,
                s.Quantity,
                s.NextBillingDate,
                s.CancelAtPeriodEnd,
                s.IsPaused,
                s.IsDigitalProduct,
                s.PaymentFailureCount
            }).ToList()
        };
    }
}
