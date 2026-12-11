using System.Globalization;
using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Reporting;

[Action(
    MerchelloAutomateConstants.ActionAliases.GetSalesSummary,
    "Get Sales Summary",
    Description = "Retrieves Merchello gross sales, order volume, fulfilment count, and overdue invoice KPIs for scheduled executive digests.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-chart-curve",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Reports.Read)]
public sealed class GetSalesSummaryAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<GetSalesSummaryActionSettings, GetSalesSummaryActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<GetSalesSummaryActionSettings>();
        var period = string.IsNullOrWhiteSpace(settings.Period) ? "Yesterday" : settings.Period.Trim();

        if (!TryResolveWindow(period, settings.StartDateUtc, settings.EndDateUtc, out var startUtc, out var endUtc, out var err))
        {
            return err!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInOptionalStoreScopeAsync(scope.ServiceProvider, settings.StoreId, async () =>
        {
            var reportingService = scope.ServiceProvider.GetRequiredService<IReportingService>();
            var storeSettingsService = scope.ServiceProvider.GetService<IMerchelloStoreSettingsService>();

            var summary = await reportingService.GetAnalyticsSummaryAsync(startUtc, endUtc, cancellationToken);
            var orderStats = await reportingService.GetOrderStatsAsync(cancellationToken);

            var storeCurrency = orderStats.CurrencyCode;
            if (string.IsNullOrWhiteSpace(storeCurrency) && storeSettingsService is not null)
            {
                var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
                storeCurrency = runtime.Merchello.StoreCurrencyCode;
            }

            context.LogInfo(
                $"Retrieved sales summary ({period}: {startUtc:yyyy-MM-dd} to {endUtc:yyyy-MM-dd}): grossSales={summary.GrossSales} {storeCurrency}, orders={summary.TotalOrders}.");

            return Success(new GetSalesSummaryActionOutput
            {
                Period = period,
                StartDateUtc = startUtc,
                EndDateUtc = endUtc,
                StoreCurrencyCode = storeCurrency ?? string.Empty,
                GrossSales = summary.GrossSales,
                GrossSalesChangePercent = summary.GrossSalesChange,
                ReturningCustomerRate = summary.ReturningCustomerRate,
                OrdersFulfilled = summary.OrdersFulfilled,
                TotalOrders = summary.TotalOrders,
                OrdersToday = orderStats.OrdersToday,
                ItemsOrderedToday = orderStats.ItemsOrderedToday,
                OrdersFulfilledToday = orderStats.OrdersFulfilledToday,
                OutstandingInvoiceCount = orderStats.OutstandingInvoiceCount,
                OverdueInvoiceCount = orderStats.OverdueInvoiceCount,
                TotalOutstandingValue = orderStats.TotalOutstandingValue
            });
        }, cancellationToken, context);
    }

    private static bool TryResolveWindow(
        string period,
        string? customStart,
        string? customEnd,
        out DateTime startUtc,
        out DateTime endUtc,
        out ActionResult? errorResult)
    {
        errorResult = null;
        var todayUtc = DateTime.UtcNow.Date;

        switch (period.ToLowerInvariant())
        {
            case "today":
                startUtc = todayUtc;
                endUtc = DateTime.UtcNow;
                return true;

            case "yesterday":
                startUtc = todayUtc.AddDays(-1);
                endUtc = todayUtc.AddTicks(-1);
                return true;

            case "last7days":
                startUtc = todayUtc.AddDays(-7);
                endUtc = DateTime.UtcNow;
                return true;

            case "last30days":
                startUtc = todayUtc.AddDays(-30);
                endUtc = DateTime.UtcNow;
                return true;

            case "custom":
                if (!DateTime.TryParse(
                        customStart?.Trim(),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                        out startUtc) ||
                    !DateTime.TryParse(
                        customEnd?.Trim(),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                        out endUtc))
                {
                    startUtc = default;
                    endUtc = default;
                    errorResult = ActionResult.Failed(
                        new ArgumentException("Both StartDateUtc and EndDateUtc must be valid ISO 8601 dates when Period is Custom."),
                        StepRunErrorCategory.Validation);
                    return false;
                }

                if (endUtc < startUtc)
                {
                    errorResult = ActionResult.Failed(
                        new ArgumentException("EndDateUtc must be on or after StartDateUtc."),
                        StepRunErrorCategory.Validation);
                    return false;
                }

                return true;

            default:
                startUtc = default;
                endUtc = default;
                errorResult = ActionResult.Failed(
                    new ArgumentException($"Unsupported reporting period '{period}'. Use Today, Yesterday, Last7Days, Last30Days, or Custom."),
                    StepRunErrorCategory.Validation);
                return false;
        }
    }
}
