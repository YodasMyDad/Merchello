using System.Globalization;
using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Retrieves KPI summary metrics and detailed sales breakdown for a date window.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetSalesAnalytics,
    "Get Merchello Sales Analytics",
    ScopeId = MerchelloAIConstants.ToolScopes.AnalyticsRead,
    Tags = ["merchello", "analytics", "sales", "revenue", "reporting"])]
public sealed class GetSalesAnalyticsTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<GetSalesAnalyticsArgs>
{
    public override string Description =>
        "Gets Merchello store sales analytics for a date range, including gross sales, net sales, discounts, returns, shipping charges, taxes, gross profit, gift cards sold (not part of the sales), order volume, fulfillment counts, returning customer rate, and period-over-period percentage changes.";

    protected override string? DescribeInvocation(GetSalesAnalyticsArgs args)
    {
        if (!string.IsNullOrWhiteSpace(args.StartDate) || !string.IsNullOrWhiteSpace(args.EndDate))
        {
            return $"Querying sales analytics ({args.StartDate ?? "default"} to {args.EndDate ?? "today"})";
        }

        var days = Math.Clamp(args.Days ?? 30, 1, 365);
        return $"Querying sales analytics for the last {days} days";
    }

    protected override async Task<object> ExecuteAsync(
        GetSalesAnalyticsArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Reports.Read))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Reports.Read);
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

        var todayUtc = DateTime.UtcNow.Date;
        DateTime endDate;
        DateTime startDate;

        if (!string.IsNullOrWhiteSpace(args.EndDate))
        {
            if (!DateTime.TryParse(args.EndDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out endDate))
            {
                return MerchelloAIToolResults.InvalidArgument($"Invalid endDate '{args.EndDate}'. Expected ISO-8601 date (yyyy-MM-dd).");
            }
        }
        else
        {
            endDate = todayUtc.AddDays(1).AddTicks(-1);
        }

        if (!string.IsNullOrWhiteSpace(args.StartDate))
        {
            if (!DateTime.TryParse(args.StartDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out startDate))
            {
                return MerchelloAIToolResults.InvalidArgument($"Invalid startDate '{args.StartDate}'. Expected ISO-8601 date (yyyy-MM-dd).");
            }
        }
        else
        {
            var days = Math.Clamp(args.Days ?? 30, 1, 365);
            startDate = endDate.Date.AddDays(-(days - 1));
        }

        if (startDate > endDate)
        {
            return MerchelloAIToolResults.InvalidArgument("startDate must be earlier than or equal to endDate.");
        }

        var storeSettingsService = scope.ServiceProvider.GetRequiredService<IMerchelloStoreSettingsService>();
        var reportingService = scope.ServiceProvider.GetRequiredService<IReportingService>();

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var summary = await reportingService.GetAnalyticsSummaryAsync(startDate, endDate, cancellationToken);
        var breakdown = await reportingService.GetSalesBreakdownAsync(startDate, endDate, cancellationToken);

        return new
        {
            currencyCode = runtime.Merchello.StoreCurrencyCode,
            period = new
            {
                startDateUtc = startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                endDateUtc = endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            },
            summary = new
            {
                grossSales = summary.GrossSales,
                grossSalesChangePercent = summary.GrossSalesChange,
                totalOrders = summary.TotalOrders,
                totalOrdersChangePercent = summary.TotalOrdersChange,
                ordersFulfilled = summary.OrdersFulfilled,
                ordersFulfilledChangePercent = summary.OrdersFulfilledChange,
                returningCustomerRate = summary.ReturningCustomerRate,
                returningCustomerRateChangePercent = summary.ReturningCustomerRateChange
            },
            breakdown = new
            {
                grossSales = breakdown.GrossSales,
                discounts = breakdown.Discounts,
                returns = breakdown.Returns,
                netSales = breakdown.NetSales,
                shippingCharges = breakdown.ShippingCharges,
                taxes = breakdown.Taxes,
                totalSales = breakdown.TotalSales,
                totalCost = breakdown.TotalCost,
                grossProfit = breakdown.GrossProfit,
                grossProfitMarginPercent = breakdown.GrossProfitMargin,
                giftCardsSold = breakdown.GiftCardsSold
            }
        };
    }
}
