using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.StepTypes;

namespace Merchello.Automate.Actions.Orders;

[Action(
    MerchelloAutomateConstants.ActionAliases.GetInvoice,
    "Get Invoice",
    Description = "Retrieves a Merchello invoice with totals, payment status, risk level, and fulfilment order summaries.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-receipt-dollar",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class GetInvoiceAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<GetInvoiceActionSettings, GetInvoiceActionOutput>(infrastructure, serviceScopeFactory)
{
    public override IReadOnlyList<StepOutcome> GetOutcomes() =>
    [
        new(MerchelloAutomateConstants.Outcomes.Found, "Found") { IsDefault = true },
        new(MerchelloAutomateConstants.Outcomes.NotFound, "Not Found")
    ];

    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<GetInvoiceActionSettings>();
        if (!TryParseRequiredGuid(settings.InvoiceId, nameof(settings.InvoiceId), out var invoiceId, out var validationError))
        {
            return validationError!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInInvoiceStoreScopeAsync(scope.ServiceProvider, context, invoiceId, async () =>
        {
            var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();
            var paymentService = scope.ServiceProvider.GetRequiredService<IPaymentService>();

            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
            if (invoice is null)
            {
                context.LogInfo($"Invoice {invoiceId} was not found.");
                return SuccessWithOutcome(
                    MerchelloAutomateConstants.Outcomes.NotFound,
                    new GetInvoiceActionOutput { Found = false, InvoiceId = invoiceId });
            }

            var payments = invoice.Payments ?? (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken)).ToList();
            var paymentDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = payments,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            });

            var orders = (invoice.Orders ?? [])
                .Select(o => new AutomateInvoiceOrderSummary
                {
                    OrderId = o.Id,
                    WarehouseId = o.WarehouseId,
                    Status = o.Status.ToString(),
                    ShippingCost = o.ShippingCost,
                    LineItemCount = o.LineItems?.Count ?? 0,
                    ShipmentCount = o.Shipments?.Count ?? 0
                })
                .ToList();

            var output = new GetInvoiceActionOutput
            {
                Found = true,
                InvoiceId = invoice.Id,
                InvoiceNumber = invoice.InvoiceNumber,
                CustomerId = invoice.CustomerId != Guid.Empty ? invoice.CustomerId : null,
                CustomerEmail = invoice.BillingAddress?.Email,
                SourceType = invoice.Source?.Type ?? Merchello.Core.Constants.InvoiceSources.Web,
                Channel = invoice.Channel,
                PurchaseOrder = invoice.PurchaseOrder,
                IsCancelled = invoice.IsCancelled,
                DueDateUtc = invoice.DueDate,
                SubTotal = invoice.SubTotal,
                Discount = invoice.Discount,
                Tax = invoice.Tax,
                Total = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                TotalInStoreCurrency = invoice.TotalInStoreCurrency ?? invoice.Total,
                StoreCurrencyCode = invoice.StoreCurrencyCode,
                PricingExchangeRate = invoice.PricingExchangeRate,
                PaymentStatus = paymentDetails.Status.ToString(),
                TotalPaid = paymentDetails.TotalPaid,
                TotalRefunded = paymentDetails.TotalRefunded,
                BalanceDue = paymentDetails.BalanceDue,
                BalanceDueInStoreCurrency = paymentDetails.BalanceDueInStoreCurrency,
                HasActiveDispute = paymentDetails.HasActiveDispute,
                MaxRiskScore = paymentDetails.MaxRiskScore,
                RiskLevel = paymentDetails.RiskLevel,
                OrderCount = orders.Count,
                Orders = orders,
                DateCreatedUtc = invoice.DateCreated
            };

            context.LogInfo($"Loaded invoice {invoice.InvoiceNumber} ({output.PaymentStatus}, balance due: {output.BalanceDue} {output.CurrencyCode}).");
            return SuccessWithOutcome(MerchelloAutomateConstants.Outcomes.Found, output);
        }, cancellationToken);
    }
}
