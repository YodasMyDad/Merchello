using System.Globalization;
using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Orders;

[Action(
    MerchelloAutomateConstants.ActionAliases.SearchInvoices,
    "Search Invoices",
    Description = "Searches Merchello invoices with bounded results designed for scheduled digests and For Each workflow loops.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-search",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class SearchInvoicesAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory,
    IOptionsMonitor<MerchelloAutomateOptions> optionsMonitor)
    : MerchelloActionBase<SearchInvoicesActionSettings, SearchInvoicesActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<SearchInvoicesActionSettings>();

        if (!TryParseOptionalGuid(settings.CustomerId, nameof(settings.CustomerId), out var customerId, out var custErr))
        {
            return custErr!;
        }

        if (!TryParseOptionalDate(settings.DateFromUtc, nameof(settings.DateFromUtc), out var dateFrom, out var fromErr))
        {
            return fromErr!;
        }

        if (!TryParseOptionalDate(settings.DateToUtc, nameof(settings.DateToUtc), out var dateTo, out var toErr))
        {
            return toErr!;
        }

        var hardCap = Math.Clamp(optionsMonitor.CurrentValue.MaxSearchResults, 1, 100);
        var requested = settings.MaxResults ?? hardCap;
        var limit = Math.Clamp(requested, 1, hardCap);

        InvoicePaymentStatusFilter? paymentFilter = null;
        if (!string.IsNullOrWhiteSpace(settings.PaymentStatus) &&
            Enum.TryParse<InvoicePaymentStatusFilter>(settings.PaymentStatus.Trim(), ignoreCase: true, out var parsedPay))
        {
            paymentFilter = parsedPay;
        }

        InvoiceFulfillmentStatusFilter? fulfillmentFilter = null;
        if (!string.IsNullOrWhiteSpace(settings.FulfillmentStatus) &&
            Enum.TryParse<InvoiceFulfillmentStatusFilter>(settings.FulfillmentStatus.Trim(), ignoreCase: true, out var parsedFul))
        {
            fulfillmentFilter = parsedFul;
        }

        var cancellationFilter = InvoiceCancellationStatusFilter.Active;
        if (!string.IsNullOrWhiteSpace(settings.CancellationStatus) &&
            Enum.TryParse<InvoiceCancellationStatusFilter>(settings.CancellationStatus.Trim(), ignoreCase: true, out var parsedCancel))
        {
            cancellationFilter = parsedCancel;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInOptionalStoreScopeAsync(scope.ServiceProvider, settings.StoreId, async () =>
        {
            var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();

            var page = await invoiceService.QueryInvoices(
                new InvoiceQueryParameters
                {
                    CurrentPage = 1,
                    AmountPerPage = limit,
                    NoTracking = true,
                    Search = string.IsNullOrWhiteSpace(settings.Search) ? null : settings.Search.Trim(),
                    CustomerId = customerId,
                    PaymentStatusFilter = paymentFilter,
                    FulfillmentStatusFilter = fulfillmentFilter,
                    CancellationStatusFilter = cancellationFilter,
                    SourceType = string.IsNullOrWhiteSpace(settings.SourceType) ? null : settings.SourceType.Trim(),
                    DateFrom = dateFrom,
                    DateTo = dateTo
                },
                cancellationToken);

            var items = page.Items.Select(inv => new AutomateInvoiceSearchItem
            {
                InvoiceId = inv.Id,
                InvoiceNumber = inv.InvoiceNumber,
                CustomerId = inv.CustomerId != Guid.Empty ? inv.CustomerId : null,
                CustomerEmail = inv.BillingAddress?.Email,
                SourceType = inv.Source?.Type ?? Merchello.Core.Constants.InvoiceSources.Web,
                Channel = inv.Channel,
                Total = inv.Total,
                CurrencyCode = inv.CurrencyCode,
                TotalInStoreCurrency = inv.TotalInStoreCurrency ?? inv.Total,
                StoreCurrencyCode = inv.StoreCurrencyCode ?? inv.CurrencyCode,
                IsCancelled = inv.IsCancelled,
                DueDateUtc = inv.DueDate,
                DateCreatedUtc = inv.DateCreated,
                OrderCount = inv.Orders?.Count ?? 0
            }).ToList();

            context.LogInfo($"Found {page.TotalItems} matching invoice(s); returning {items.Count} (limit {limit}).");
            return Success(new SearchInvoicesActionOutput
            {
                TotalCount = page.TotalItems,
                ReturnedCount = items.Count,
                HasMore = page.TotalItems > items.Count,
                Invoices = items
            });
        }, cancellationToken, context);
    }

    private static bool TryParseOptionalDate(
        string? raw,
        string fieldName,
        out DateTime? parsed,
        out ActionResult? errorResult)
    {
        parsed = null;
        errorResult = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (DateTime.TryParse(
                raw.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var dt))
        {
            parsed = dt;
            return true;
        }

        errorResult = ActionResult.Failed(
            new ArgumentException($"Field '{fieldName}' must be a valid ISO 8601 date/time, but received '{raw}'."),
            StepRunErrorCategory.Validation);
        return false;
    }
}
