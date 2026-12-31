using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Orders;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.InvoicePaid,
    "Invoice Paid",
    Description = "Fires once when a Merchello invoice reaches fully paid status (direct payment or manual capture).",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-check",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class InvoicePaidTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        InvoicePaidTriggerSettings,
        InvoicePaidTriggerOutput,
        MerchelloAutomateInvoicePaidNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateInvoicePaidNotification notification)
    {
        var output = new InvoicePaidTriggerOutput
        {
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            PaymentId = notification.PaymentId,
            PaymentProviderAlias = notification.PaymentProviderAlias,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail,
            MemberKey = notification.MemberKey,
            SourceType = notification.SourceType,
            AmountPaid = notification.AmountPaid,
            CurrencyCode = notification.CurrencyCode,
            TotalInStoreCurrency = notification.TotalInStoreCurrency,
            StoreCurrencyCode = notification.StoreCurrencyCode,
            IsDigitalOnly = notification.IsDigitalOnly,
            PaidAtUtc = notification.PaidAtUtc
        };

        // Deterministic per-invoice idempotency key prevents double-firing across payment/capture transitions.
        yield return CreateTriggerEvent(notification, output, notification.InvoiceId, notification.SettlingPaymentId);
    }

    protected override bool CanHandle(InvoicePaidTriggerOutput output, InvoicePaidTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return MatchesOptionalString(settings.PaymentProviderAlias, output.PaymentProviderAlias)
            && MatchesOptionalString(settings.SourceType, output.SourceType)
            && MatchesOptionalMinDecimal(settings.MinTotalInStoreCurrency, output.TotalInStoreCurrency);
    }
}
